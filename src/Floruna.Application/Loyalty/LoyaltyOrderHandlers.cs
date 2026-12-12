using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Domain.Catalog;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;

namespace Floruna.Application.Loyalty;

/// <summary>
/// Reage às mudanças de status do pedido pela OUTBOX (consistência eventual, mas garantida):
/// <list type="bullet">
/// <item><b>entregue</b>: credita cashback (por categoria) e pontos, atualiza histórico e nível.</item>
/// <item><b>cancelado</b>: retira o que o pedido gerou (o que sobrou dos lotes), devolve o cashback usado e reavalia o nível.</item>
/// </list>
/// Acumular e estornar são dois lados do mesmo fato; ficam juntos para um não ser ligado sem o outro.
/// Idempotência em duas camadas: marcador no pedido (gravado na MESMA transação do crédito)
/// e índice único da <c>dedupeKey</c> no razão.
/// </summary>
internal sealed class LoyaltyOrderHandlers(
    IOrderRepository orders,
    ILoyaltyRepository loyalty,
    ICatalogRepository catalog,
    ITenantContext tenantContext,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : INotificationHandler<DomainEventNotification<OrderStatusChanged>>
{
    public async Task Handle(DomainEventNotification<OrderStatusChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var task = notification.Event.To switch
        {
            OrderStatus.Entregue => AccrueAsync(notification.Event.OrderId, cancellationToken),
            OrderStatus.Cancelado => ReverseAsync(notification.Event.OrderId, cancellationToken),
            _ => Task.CompletedTask,
        };
        await task;
    }

    private async Task AccrueAsync(OrderId orderId, CancellationToken cancellationToken)
    {
        if (tenantContext.Tenant is not { } tenant || !PlanCatalog.For(tenant.EffectivePlan).Allows(PlanFeature.Loyalty))
        {
            return;
        }

        var program = await loyalty.GetProgramAsync(cancellationToken);
        if (program is not { Enabled: true })
        {
            return;
        }

        // A conta nasce fora da trava (como o ensure do Nest): a trava abaixo precisa de uma linha para travar.
        var snapshot = await orders.GetAsync(orderId, cancellationToken);
        if (snapshot is not { Status: OrderStatus.Entregue, Customer.Email: { } buyer })
        {
            return;
        }

        await EnsureAccountAsync(snapshot.TenantId, buyer, cancellationToken);
        var items = await EarnItemsAsync(snapshot, cancellationToken);

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetAsync(orderId, ct);
            var now = clock.GetUtcNow();
            if (order is not { Status: OrderStatus.Entregue, LoyaltyAccruedAt: null, Customer.Email: { } email })
            {
                return Result.Success();
            }

            var account = await loyalty.GetForUpdateAsync(email, ct);
            if (account is null)
            {
                return Result.Success();
            }

            account.RememberName(order.Customer.Name);

            // Sem adesão (quando a loja exige), nada acumula e o pedido NÃO é marcado: o marcador significa
            // "esta compra entrou nos totais", e é o que o cancelamento usa para desfazer.
            if (program.CanAccrue(account) && order.MarkLoyaltyAccrued(now))
            {
                order.LinkLoyaltyAccount(account.Id);
                // A base é o que foi pago em dinheiro, rateado por item: o cashback pode variar por categoria.
                var net = LoyaltyEarning.Prorate(items, order.DiscountCents + order.CashbackUsedCents);
                var merchandiseNet = net.Sum(i => i.AmountCents);
                var cashback = net.Sum(i => LoyaltyEarning.Percent(i.AmountCents, program.CashbackPercentFor(i.Category)));
                var points = LoyaltyEarning.Points(merchandiseNet, program.PointsPerBrl);
                var shortId = order.Id.ToString()[..8];

                account.Earn(cashback, program.CashbackExpiry(now), LoyaltyKeys.Earn(order.Id.Value), $"Cashback do pedido {shortId}", now);
                account.Earn(points, program.PointsExpiry(now), LoyaltyKeys.PointsEarn(order.Id.Value), $"Pontos do pedido {shortId}", now, LoyaltyCurrency.Points);
                account.RecordPurchase(merchandiseNet, net.Select(i => i.Category).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal), program.Tiers, now);
            }

            loyalty.Track(account);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success();
        }, cancellationToken);
    }

    private async Task ReverseAsync(OrderId orderId, CancellationToken cancellationToken)
    {
        // Devolve mesmo com o programa desligado depois: o saldo era do cliente.
        var program = await loyalty.GetProgramAsync(cancellationToken) ?? LoyaltyProgram.DefaultFor(tenantContext.RequiredTenantId);
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetAsync(orderId, ct);
            var now = clock.GetUtcNow();
            if (order is not { LoyaltyAccountId: { } accountId } || (order.CashbackUsedCents <= 0 && order.LoyaltyAccruedAt is null) || !order.MarkLoyaltyReversed(now))
            {
                return Result.Success();
            }

            var account = await loyalty.GetByIdForUpdateAsync(accountId, ct);
            if (account is null)
            {
                return Result.Success();
            }

            // O que o pedido GEROU: retira o que sobrou dos lotes e desfaz a contribuição ao nível.
            account.RevokeEarned(LoyaltyKeys.Earn(order.Id.Value), "Pedido cancelado", now);
            account.RevokeEarned(LoyaltyKeys.PointsEarn(order.Id.Value), "Pedido cancelado", now);
            if (order.LoyaltyAccruedAt is not null)
            {
                account.UndoPurchase(Math.Max(0, order.SubtotalCents - order.DiscountCents - order.CashbackUsedCents), program.Tiers);
            }

            // O que o pedido USOU volta como lote novo.
            if (order.CashbackUsedCents > 0)
            {
                account.ReverseRedemption(order.CashbackUsedCents, program.CashbackExpiry(now), LoyaltyKeys.Reverse(order.Id.Value), now);
            }

            loyalty.Track(account);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success();
        }, cancellationToken);
    }

    private async Task EnsureAccountAsync(TenantId tenantId, string email, CancellationToken cancellationToken)
    {
        var normalized = email.Trim().ToLowerInvariant();
        if (await loyalty.FindAsync(normalized, cancellationToken) is not null)
        {
            return;
        }

        // Corrida com outra réplica cai no índice único e a outbox tenta de novo, já com a conta criada.
        loyalty.Add(LoyaltyAccount.Open(tenantId, normalized, clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Itens com a categoria (legada) do produto: decide o percentual de cashback de cada linha. Produto excluído
    /// depois da venda cai em categoria vazia e usa o percentual padrão, em vez de derrubar o acúmulo.
    /// </summary>
    private async Task<List<EarnItem>> EarnItemsAsync(Order order, CancellationToken ct)
    {
        var categories = new Dictionary<ProductId, string>();
        foreach (var productId in order.Items.Select(i => i.ProductId).Distinct())
        {
            categories[productId] = await catalog.GetProductAsync(productId, ct) is { } product ? product.Category.ToString().ToLowerInvariant() : string.Empty;
        }

        return [.. order.Items.Select(i => new EarnItem(categories[i.ProductId], i.UnitPriceCents * i.Quantity))];
    }
}

public sealed record EarnItem(string Category, long AmountCents);

/// <summary>Contas do acúmulo (funções puras, as mesmas do <c>loyalty-policy.ts</c> do Nest).</summary>
public static class LoyaltyEarning
{
    /// <summary>
    /// Rateia uma dedução do pedido (desconto + cashback usado) entre os itens, na proporção do valor. A sobra da divisão
    /// inteira sai dos itens maiores, um centavo por vez: a soma dos líquidos bate EXATAMENTE com o total.
    /// </summary>
    public static IReadOnlyList<EarnItem> Prorate(IReadOnlyList<EarnItem> items, long deduction)
    {
        ArgumentNullException.ThrowIfNull(items);
        var total = items.Sum(i => Math.Max(0, i.AmountCents));
        var toDeduct = Math.Max(0, Math.Min(deduction, total));
        if (items.Count == 0)
        {
            return [];
        }

        if (toDeduct == 0 || total == 0)
        {
            return [.. items.Select(i => i with { AmountCents = Math.Max(0, i.AmountCents) })];
        }

        long distributed = 0;
        var net = items.Select(i =>
        {
            var amount = Math.Max(0, i.AmountCents);
            var share = (long)Math.Floor((decimal)amount * toDeduct / total);
            distributed += share;
            return i with { AmountCents = amount - share };
        }).ToList();

        var remainder = toDeduct - distributed;
        foreach (var index in Enumerable.Range(0, net.Count).OrderByDescending(i => net[i].AmountCents).ToList())
        {
            if (remainder <= 0)
            {
                break;
            }

            var take = Math.Min(remainder, net[index].AmountCents);
            net[index] = net[index] with { AmountCents = net[index].AmountCents - take };
            remainder -= take;
        }

        return net;
    }

    /// <summary>Percentual de um valor, arredondado como o <c>Math.round</c> do Nest.</summary>
    public static long Percent(long amountCents, decimal percent) =>
        (long)Math.Round(amountCents * Math.Clamp(percent, 0, 100) / 100m, MidpointRounding.AwayFromZero);

    /// <summary>Pontos da compra: por real de mercadoria paga, para baixo.</summary>
    public static long Points(long merchandiseNetCents, int pointsPerBrl, decimal multiplier = 1) =>
        (long)Math.Floor(merchandiseNetCents / 100m * Math.Max(0, pointsPerBrl) * Math.Max(0, multiplier));
}
