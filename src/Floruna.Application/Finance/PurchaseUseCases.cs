using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Catalog;
using Floruna.Domain.Finance;
using Floruna.Domain.Inventory;
using Floruna.SharedKernel;

namespace Floruna.Application.Finance;

/// <summary>
/// Compras a fornecedor: rascunho → enviada (contas a pagar por parcela) → recebida. O recebimento dá
/// entrada no estoque (lote com custo e validade) e registra a conferência NA MESMA transação: diferente
/// do Nest, que reserva a linha antes e aplica depois, aqui não existe meio-termo visível.
/// </summary>
internal sealed class PurchaseHandlers(
    IFinanceRepository repository,
    IFinanceQueries queries,
    ICatalogRepository catalog,
    IInventoryRepository inventory,
    ICatalogCache cache,
    IUnitOfWork unitOfWork,
    ITenantContext tenantContext,
    TimeProvider clock)
    : ICommandHandler<CreatePurchaseCommand, PurchaseOrderResponse>,
      ICommandHandler<OrderPurchaseCommand, PurchaseOrderResponse>,
      ICommandHandler<ReceivePurchaseCommand, PurchaseOrderResponse>
{
    public async Task<Result<PurchaseOrderResponse>> Handle(CreatePurchaseCommand request, CancellationToken cancellationToken)
    {
        var supplier = await repository.GetSupplierAsync(Guid.Parse(request.SupplierId!), cancellationToken);
        if (supplier is null)
        {
            return FinanceErrors.Invalid("Fornecedor inválido.");
        }

        var items = new List<PurchaseItem>();
        foreach (var input in request.Items!)
        {
            var product = await catalog.GetProductAsync(new ProductId(Guid.Parse(input.ProductId!)), cancellationToken);
            if (product is null)
            {
                return FinanceErrors.Invalid($"Produto inválido: {input.ProductId}");
            }

            items.Add(new PurchaseItem(product.Id.Value, product.Name, input.Quantity, 0, input.UnitCost, FinanceDates.ParseOptional(input.ExpiresAt)));
        }

        var now = clock.GetUtcNow();
        var purchase = PurchaseOrder.Create(
            tenantContext.RequiredTenantId, NewNumber(now), supplier, items, request.FreightAmount ?? 0, request.DiscountAmount ?? 0,
            [.. request.PaymentPlan!.Select(p => (FinanceDates.ParseOptional(p.DueDate)!.Value, p.Amount))],
            FinanceDates.ParseOptional(request.ExpectedAt), request.Notes ?? string.Empty, request.By, now);
        if (purchase.IsFailure)
        {
            return purchase.Error;
        }

        repository.Add(purchase.Value);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Error.Conflict("CONFLICT", "Outra compra foi criada no mesmo instante; tente de novo.");
        }

        return PurchaseOrderResponse.From(purchase.Value);
    }

    public async Task<Result<PurchaseOrderResponse>> Handle(OrderPurchaseCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await repository.EnsureDefaultsAsync(now, cancellationToken);
        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var purchase = await repository.GetPurchaseForUpdateAsync(request.PurchaseOrderId, ct);
            if (purchase is null || purchase.Status != PurchaseOrderStatus.Draft)
            {
                return Result.Failure<PurchaseOrderResponse>(FinanceErrors.Invalid("Compra não está em rascunho."));
            }

            var category = await repository.CategoryIdBySystemKeyAsync("purchases", ct);
            var entryIds = new List<Guid>();
            foreach (var part in purchase.PaymentPlan)
            {
                // Uma conta a pagar por parcela; a chave da origem torna a geração idempotente.
                var sourceKey = $"payable:purchase:{purchase.Id}:installment:{part.Installment}";
                var entry = await repository.FindEntryBySourceKeyAsync(sourceKey, ct);
                if (entry is null)
                {
                    var created = FinancialEntry.Create(tenantContext.RequiredTenantId, new FinancialEntryDraft(
                        FinanceDirection.Payable, $"{purchase.Number} · Parcela {part.Installment}", "supplier", purchase.SupplierId.ToString(),
                        purchase.SupplierName, category, part.DueDate, null, part.Amount, string.Empty),
                        new FinancialOrigin("purchase", purchase.Id.ToString(), part.Installment, sourceKey), "sistema", now);
                    if (created.IsFailure)
                    {
                        return Result.Failure<PurchaseOrderResponse>(created.Error);
                    }

                    entry = created.Value;
                    repository.Add(entry);
                }

                entryIds.Add(entry.Id);
            }

            var ordered = purchase.MarkOrdered(entryIds, now);
            if (ordered.IsFailure)
            {
                return Result.Failure<PurchaseOrderResponse>(ordered.Error);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(PurchaseOrderResponse.From(purchase));
        }, cancellationToken);
    }

    public async Task<Result<PurchaseOrderResponse>> Handle(ReceivePurchaseCommand request, CancellationToken cancellationToken)
    {
        Result<PurchaseOrderResponse> outcome;
        try
        {
            outcome = await unitOfWork.ExecuteInTransactionAsync(ct => ReceiveAsync(request, ct), cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // Dois "receber" com a mesma chave ao mesmo tempo: o segundo perde a corrida e devolve o estado gravado.
            outcome = await CurrentAsync(request.PurchaseOrderId, cancellationToken);
        }

        if (outcome.IsSuccess)
        {
            await cache.InvalidateAsync(cancellationToken); // a disponibilidade mudou: a vitrine precisa ver
        }

        return outcome;
    }

    private async Task<Result<PurchaseOrderResponse>> ReceiveAsync(ReceivePurchaseCommand request, CancellationToken ct)
    {
        var purchase = await repository.GetPurchaseForUpdateAsync(request.PurchaseOrderId, ct);
        if (purchase is null)
        {
            return FinanceErrors.Invalid("Compra não pode ser recebida.");
        }

        // Depois da trava da compra: o segundo clique espera o primeiro e encontra a conferência gravada.
        if (await repository.FindReceiptByKeyAsync(request.IdempotencyKey!, ct) is not null)
        {
            return PurchaseOrderResponse.From(purchase); // repetição: nada entra no estoque de novo
        }

        var planned = purchase.PlanReceipt([.. request.Items!.Select(i =>
            (Guid.Parse(i.ProductId!), i.Quantity, i.UnitCost, FinanceDates.ParseOptional(i.ExpiresAt)))]);
        if (planned.IsFailure)
        {
            return planned.Error;
        }

        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        var note = $"Recebimento {purchase.Number}";
        var lines = planned.Value.ToArray();
        var locked = new Dictionary<Guid, (Product Product, StockItem Item)>();
        // Trava o estoque em ordem crescente de produto (mesma ordem do checkout): sem deadlock entre operações.
        foreach (var index in Enumerable.Range(0, lines.Length).OrderBy(i => lines[i].ProductId))
        {
            var line = lines[index];
            var productId = new ProductId(line.ProductId);
            if (!locked.TryGetValue(line.ProductId, out var target))
            {
                var found = await catalog.GetProductAsync(productId, ct);
                if (found is null)
                {
                    return FinanceErrors.Invalid($"Produto inválido: {line.ProductId}");
                }

                var stock = await inventory.GetForUpdateAsync(productId, ct);
                if (stock is null)
                {
                    stock = StockItem.Open(productId, tenantId);
                    inventory.Add(stock);
                }

                locked[line.ProductId] = target = (found, stock);
            }

            var (product, item) = target;

            product.UpdateCost(line.UnitCost, now);
            var change = item.Receive(line.Quantity, line.ExpiresAt, line.UnitCost, note, request.By, now);
            var movement = StockMovement.Record(tenantId, productId, product.Name, change, note, request.By, now);
            inventory.Add(movement);
            lines[index] = line with { MovementId = movement.Id };
        }

        var receipt = new GoodsReceipt(tenantId, purchase.Id, lines, request.Notes ?? string.Empty, request.By, request.IdempotencyKey!, now);
        repository.Add(receipt);

        // O recebido é DERIVADO das conferências (as anteriores + esta), não acumulado.
        var received = (await repository.ReceiptsOfAsync(purchase.Id, ct)).Append(receipt)
            .SelectMany(r => r.Lines)
            .GroupBy(l => l.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        purchase.ApplyReceipts(received, now);
        await unitOfWork.SaveChangesAsync(ct);
        return PurchaseOrderResponse.From(purchase);
    }

    private async Task<Result<PurchaseOrderResponse>> CurrentAsync(Guid id, CancellationToken ct) =>
        await queries.PurchaseAsync(id, ct) is { } current ? current : FinanceErrors.Invalid("Compra não pode ser recebida.");

    /// <summary><c>CP-</c> + instante em base 36, como no Nest (único por loja).</summary>
    private static string NewNumber(DateTimeOffset now)
    {
        const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var value = now.ToUnixTimeMilliseconds();
        var text = string.Empty;
        do
        {
            text = digits[(int)(value % 36)].ToString(CultureInfo.InvariantCulture) + text;
            value /= 36;
        }
        while (value > 0);
        return $"CP-{text}";
    }
}
