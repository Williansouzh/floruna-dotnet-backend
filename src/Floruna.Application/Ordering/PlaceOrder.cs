using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Delivery;
using Floruna.Application.Fulfillments;
using Floruna.Application.Messaging;
using Floruna.Application.Production;
using Floruna.Application.Shipping;
using Floruna.Domain.Catalog;
using Floruna.Domain.Delivery;
using Floruna.Domain.Fulfillments;
using Floruna.Domain.Inventory;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Ordering;
using Floruna.Domain.Promotions;
using Floruna.Domain.Settings;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Ordering;

/// <summary>Checkout da vitrine (<c>POST /orders</c>). Login opcional: <paramref name="CustomerId"/> vem do token, se houver.</summary>
/// <param name="SessionEmail">E-mail DO TOKEN do cliente: a única carteira de onde o cashback pode sair.</param>
public sealed record PlaceOrderCommand(CheckoutInput Input, Guid? CustomerId, string? SessionEmail = null) : ICommand<OrderEnvelope>;

internal sealed partial class PlaceOrderValidator : AbstractValidator<PlaceOrderCommand>
{
    public PlaceOrderValidator()
    {
        RuleFor(x => x.Input.CustomerName).NotEmpty().Length(2, 120).WithMessage("Informe o nome (2 a 120 caracteres).");
        RuleFor(x => x.Input.CustomerPhone).Matches(Phone()).WithMessage("Telefone inválido. Use (11) 99999-9999.");
        RuleFor(x => x.Input.CustomerEmail).EmailAddress().When(x => !string.IsNullOrEmpty(x.Input.CustomerEmail)).WithMessage("Email inválido.");
        RuleFor(x => x.Input.Items).NotEmpty().WithMessage("O carrinho está vazio.");
        RuleFor(x => x.Input.Items!.Count).LessThanOrEqualTo(50).When(x => x.Input.Items is not null).WithMessage("O carrinho excede o limite de 50 itens.");
        RuleForEach(x => x.Input.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.ProductId).NotEmpty().WithMessage("Produto inválido.");
            item.RuleFor(i => i.Quantity).InclusiveBetween(1, 100).WithMessage("Quantidade deve estar entre 1 e 100.");
        });
        RuleFor(x => x.Input.DeliveryMethod).Must(m => DeliveryMethodContract.Parse(m) is not null).WithMessage("Forma de entrega inválida.");
        RuleFor(x => x.Input.Address).NotNull().When(x => x.Input.DeliveryMethod != "retirada").WithMessage("Informe o endereço de entrega.");
        RuleFor(x => x.Input.Address!.ZipCode).Matches(@"^\d{5}-?\d{3}$").When(x => x.Input.Address is not null).WithMessage("CEP inválido. Use o formato 00000-000.");
        RuleFor(x => x.Input.DeliveryMethod).Must(m => m is null or "entrega").When(x => x.Input.Shipping is not null)
            .WithMessage("O frete nacional só vale para entrega: para retirar, escolha retirada sem frete.");
        RuleFor(x => x.Input.Shipping!.ServiceId).NotEmpty().When(x => x.Input.Shipping is not null).WithMessage("Escolha a opção de frete.");
        RuleFor(x => x.Input.Shipping!.Document).Must(d => TaxDocument.IsValid(d)).When(x => x.Input.Shipping is { ServiceId: not ShippingProviders.FallbackServiceId })
            .WithMessage("Informe um CPF ou CNPJ válido do destinatário para o envio.");
        RuleFor(x => x.Input.BuyerDocument).Must(d => TaxDocument.IsValid(d)).When(x => !string.IsNullOrWhiteSpace(x.Input.BuyerDocument))
            .WithMessage("Informe um CPF ou CNPJ válido para a nota fiscal.");
        RuleFor(x => x.Input.GiftCard!.Message).NotEmpty().MaximumLength(300).When(x => x.Input.GiftCard is not null).WithMessage("A mensagem do cartão deve ter até 300 caracteres.");
        RuleFor(x => x.Input.IdempotencyKey).MaximumLength(120);
        RuleFor(x => x.Input.UseCashback).GreaterThanOrEqualTo(0).When(x => x.Input.UseCashback is not null).WithMessage("Cashback inválido.");
    }

    [GeneratedRegex(@"^\(?\d{2}\)?\s?9?\d{4}-?\d{4}$")]
    private static partial Regex Phone();
}

/// <summary>
/// O coração do negócio. Ordem dos passos (RN-40 a RN-44):
/// <list type="number">
/// <item>Idempotência: a mesma chave devolve o MESMO pedido.</item>
/// <item>Preços, frete e desconto calculados no servidor (o cliente não manda preço).</item>
/// <item>UMA transação: trava o estoque de cada produto (sempre na mesma ordem),
/// reserva, consome o cupom e a vaga de entrega, grava o pedido e os eventos (outbox).</item>
/// <item>Nada de chamada externa dentro da transação (pagamento é depois).</item>
/// </list>
/// </summary>
internal sealed class PlaceOrderHandler(
    ITenantContext tenantContext,
    IOrderRepository orders,
    OrderItemPricer pricer,
    IInventoryRepository inventory,
    ICouponRepository coupons,
    IDeliveryRepository delivery,
    DeliveryResolver deliveryResolver,
    ShippingQuoter shippingQuoter,
    IUnitOfWork unitOfWork,
    ICatalogCache cache,
    Payments.PaymentInitializer paymentInitializer,
    Loyalty.CheckoutLoyalty loyalty,
    ILoyaltyRepository loyaltyAccounts,
    Telemetry.FlorunaMetrics metrics,
    ISender sender,
    IStoreSettingsRepository storeSettings,
    OrderCompositionResolver compositions,
    Fiscal.OnlineFiscalPolicy onlineFiscal,
    TimeProvider clock) : ICommandHandler<PlaceOrderCommand, OrderEnvelope>
{
    public async Task<Result<OrderEnvelope>> Handle(PlaceOrderCommand request, CancellationToken cancellationToken)
    {
        var input = request.Input;
        if (tenantContext.Tenant is not { } tenant)
        {
            return Domain.Platform.TenantErrors.NotResolved;
        }

        // 1. Idempotência (antes de qualquer trabalho).
        if (input.IdempotencyKey is { Length: > 0 } key && await orders.FindByIdempotencyKeyAsync(key, cancellationToken) is { } existing)
        {
            return new OrderEnvelope(OrderResponse.From(existing, internalView: false));
        }

        // CPF/CNPJ só quando a loja emite a nota da entrega; fora disso o que vier é descartado (LGPD: não guardar sem uso).
        var needsDocument = input.DeliveryMethod == "entrega" && await onlineFiscal.AppliesAsync(cancellationToken);
        if (needsDocument && string.IsNullOrWhiteSpace(input.BuyerDocument))
        {
            return Domain.Fiscal.FiscalErrors.BuyerDocumentRequired;
        }

        // 2. Itens com preço DO CATÁLOGO e snapshot (RN-40, RN-43).
        var items = await pricer.PriceAsync(input.Items!, cancellationToken);
        if (items.IsFailure)
        {
            return items.Error;
        }

        var subtotal = items.Value.Sum(i => i.LineTotalCents);
        var method = DeliveryMethodContract.Parse(input.DeliveryMethod)!.Value;
        OrderShipping? nationalShipping = null;
        Result<DeliveryResolution> resolved;
        if (input.Shipping is { } choice)
        {
            // Frete nacional: o servidor recota (o valor do cliente nunca vale) e dispensa data/horário de entrega local.
            var national = await ResolveNationalShippingAsync(choice, input.Address!.ZipCode, items.Value, cancellationToken);
            if (national.IsFailure)
            {
                return national.Error;
            }

            nationalShipping = national.Value.Shipping;
            resolved = new DeliveryResolution(national.Value.FeeCents, null, string.Empty, null, null, null);
        }
        else
        {
            resolved = await deliveryResolver.ResolveAsync(method, input.Address?.ZipCode, input.DeliveryDate, input.DeliveryTimeWindow, cancellationToken);
            if (resolved.IsFailure)
            {
                return resolved.Error;
            }
        }

        // Cartão: o preço e o modelo vêm da loja, como no Nest.
        var settings = await storeSettings.GetAsync(cancellationToken);
        var giftCardResult = ResolveGiftCard(input.GiftCard, settings);
        if (giftCardResult.IsFailure)
        {
            return giftCardResult.Error;
        }

        var giftCard = giftCardResult.Value;
        var giftCardFee = giftCard is null ? 0 : settings?.GiftCardPriceCents ?? StoreSettings.DefaultGiftCardPriceCents;

        // 3. Cupom (pré-checagem; o consumo real é condicional, dentro da transação).
        var now = clock.GetUtcNow();
        Coupon? coupon = null;
        var benefit = new CouponBenefit(0, false);
        if (!string.IsNullOrWhiteSpace(input.CouponCode))
        {
            coupon = await coupons.FindActiveByCodeAsync(input.CouponCode, cancellationToken);
            if (coupon is null)
            {
                return CouponErrors.Invalid;
            }

            var uses = coupon.PerCustomerLimit is null || string.IsNullOrWhiteSpace(input.CustomerEmail)
                ? 0
                : await coupons.CountRedemptionsAsync(coupon.Id, input.CustomerEmail, cancellationToken);
            var evaluated = coupon.Evaluate(subtotal, input.CustomerEmail, uses, now);
            if (evaluated.IsFailure)
            {
                return evaluated.Error;
            }

            benefit = evaluated.Value;
        }

        // 4. Fidelidade: desconto do nível, frete grátis e cashback, pela política da loja (RN-34, RN-35).
        var quote = await loyalty.QuoteAsync(input.CustomerEmail, request.SessionEmail, subtotal, resolved.Value.FeeCents, giftCardFee,
            benefit.DiscountCents, benefit.FreeShipping, input.UseCashback ?? 0, cancellationToken);
        OrderTotals totals;
        if (quote is null)
        {
            totals = new OrderTotals(subtotal, benefit.DiscountCents, benefit.FreeShipping ? 0 : resolved.Value.FeeCents, giftCardFee);
        }
        else
        {
            var b = quote.Breakdown;
            if (quote.CouponDiscarded)
            {
                coupon = null; // o cliente não recebeu nada pelo cupom: não consome uso
            }

            totals = new OrderTotals(subtotal, b.MerchandiseDiscount, b.DeliveryFee, giftCardFee, b.CashbackUsed, b.TierDiscount);
        }

        var orderId = OrderId.New();
        var placed = Order.Place(orderId, new OrderPlacement(
            tenant.Id, input.IdempotencyKey, new CustomerContact(input.CustomerName!.Trim(), input.CustomerPhone!.Trim(), input.CustomerEmail?.Trim().ToLowerInvariant()),
            request.CustomerId, items.Value, totals, method, method == DeliveryMethod.Entrega ? input.Address : null,
            resolved.Value.Date, resolved.Value.Window, resolved.Value.ZoneId, resolved.Value.Slot?.ScopeZoneId, giftCard, coupon?.Id, coupon?.Code,
            ParseSubstitution(input.SubstitutionMode), nationalShipping, needsDocument ? TaxDocument.Digits(input.BuyerDocument) : string.Empty), now);
        if (placed.IsFailure)
        {
            return placed.Error;
        }

        var (order, accessToken) = placed.Value;

        // Fila de montagem (D-014): cada item composto vira um trabalho de bancada, com a receita congelada da compra.
        var plans = settings is { AssemblyQueueEnabled: true }
            ? await compositions.ResolveAsync(order.Items, cancellationToken)
            : [];

        Result<bool> written;
        try
        {
            written = await unitOfWork.ExecuteInTransactionAsync(ct => WriteAsync(order, coupon, quote, resolved.Value, plans, now, ct), cancellationToken);
        }
        catch (UniqueConstraintViolationException) when (input.IdempotencyKey is { Length: > 0 } raced)
        {
            // Duas requisições com a mesma chave ao mesmo tempo: o índice único decidiu.
            // A que perdeu devolve o pedido da que venceu (RN-41).
            var winner = await orders.FindByIdempotencyKeyAsync(raced, cancellationToken);
            return winner is null ? OrderErrors.NotFound : new OrderEnvelope(OrderResponse.From(winner, internalView: false));
        }

        if (written.IsFailure)
        {
            return written.Error;
        }

        await cache.InvalidateAsync(cancellationToken); // disponibilidade da vitrine mudou
        metrics.OrderPlaced("online", order.TotalCents);

        // Cobrança DEPOIS do commit: a chamada ao gateway nunca segura a transação (RN-42).
        await paymentInitializer.InitializeAsync(order.Id, cancellationToken);
        return new OrderEnvelope(OrderResponse.From(order, internalView: false, accessToken));
    }

    private sealed record NationalShipping(long FeeCents, OrderShipping Shipping);

    /// <summary>
    /// Confere a opção escolhida contra uma cotação NOVA. Se a opção sumiu ou o frete nacional deixou de valer (plano, conta
    /// desconectada, CEP de zona local), o pedido não é criado e o comprador refaz a escolha.
    /// </summary>
    private async Task<Result<NationalShipping>> ResolveNationalShippingAsync(ShippingChoiceInput choice, string zipCode, IReadOnlyList<OrderItem> items, CancellationToken cancellationToken)
    {
        var quantities = items.GroupBy(i => i.ProductId.Value).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var quote = await shippingQuoter.QuoteAsync(zipCode, quantities, cancellationToken);
        if (quote.IsFailure)
        {
            return quote.Error;
        }

        if (!quote.Value.Available)
        {
            return Error.Conflict("SHIPPING_UNAVAILABLE", "Frete nacional indisponível para este pedido. Escolha a entrega local ou a retirada.");
        }

        var document = TaxDocument.Digits(choice.Document);
        if (choice.ServiceId == ShippingProviders.FallbackServiceId)
        {
            return quote.Value.Fallback is { } fallback
                ? new NationalShipping(fallback.Fee, new OrderShipping(ShippingProviders.Fallback, ShippingProviders.FallbackServiceId, "Frete a combinar", string.Empty, fallback.Fee, 0, 0, document))
                : OptionChanged;
        }

        var option = quote.Value.Options.FirstOrDefault(o => o.ServiceId == choice.ServiceId);
        return option is null
            ? OptionChanged
            : new NationalShipping(option.Price, new OrderShipping(ShippingProviders.MelhorEnvio, option.ServiceId, option.Name, option.Carrier, option.Price, option.CarrierDays, option.EstimatedDays, document));
    }

    private static readonly Error OptionChanged = Error.Conflict("SHIPPING_OPTION_CHANGED", "A opção de frete escolhida não está mais disponível. Refaça a cotação.");

    private async Task<Result<bool>> WriteAsync(
        Order order, Coupon? coupon, Loyalty.LoyaltyQuote? quote, DeliveryResolution resolved, IReadOnlyList<OrderItemComposition> plans, DateTimeOffset now, CancellationToken ct)
    {
        // Trava o estoque SEMPRE em ordem crescente de produto: dois checkouts com os
        // mesmos itens em ordem diferente nunca esperam um pelo outro em círculo (deadlock).
        var lines = order.Items.Select((item, index) => (item, index)).OrderBy(x => x.item.ProductId.Value).ToList();
        foreach (var (item, index) in lines)
        {
            var stock = await inventory.GetForUpdateAsync(item.ProductId, ct);
            if (stock is null || stock.Hold(item.Quantity, now).IsFailure)
            {
                return OrderErrors.InsufficientStock(item.Name);
            }

            inventory.Add(StockReservation.Hold(order.TenantId, item.ProductId, item.Quantity, ReservationOwnerType.Order,
                order.Id.ToString(), ReservationKeys.For(order.Id, index), now.Add(Order.PaymentWindow).AddMinutes(15)));
        }

        if (coupon is not null)
        {
            if (!await coupons.TryClaimUseAsync(coupon.Id, now, ct))
            {
                return CouponErrors.ExhaustedDuringCheckout;
            }

            coupons.Add(new CouponRedemption(order.TenantId, coupon.Id, coupon.Code, order.Customer.Email, order.Id.Value, order.CouponDiscountCents, order.TotalCents, now));
        }

        // Cashback sai NA MESMA transação: se o pedido não for gravado, o saldo não sai.
        // A conta é travada (FOR UPDATE): dois checkouts simultâneos não gastam o mesmo saldo.
        if (quote is { Breakdown.CashbackUsed: > 0, RedeemEmail: { } redeemEmail })
        {
            var wallet = await loyaltyAccounts.GetForUpdateAsync(redeemEmail, ct);
            if (wallet is null || wallet.Redeem(order.CashbackUsedCents, LoyaltyKeys.Redeem(order.Id.Value), "Usado no pedido", now).IsFailure)
            {
                return LoyaltyErrors.InsufficientBalance;
            }

            order.LinkLoyaltyAccount(wallet.Id);
            loyaltyAccounts.Track(wallet);
        }

        if (resolved is { Date: { } date, Window: { } window, Slot: { } slot } &&
            !await delivery.TryOccupyAsync(date, window, slot.ScopeZoneId, slot.Capacity, ct))
        {
            return DeliveryCalendar.SlotFull;
        }

        if (resolved is { Date: { } slotDate, Window: { } slotWindow, Slot: { } occupied })
        {
            order.AnnounceDeliverySlot(reserved: true, occupied.Capacity, await delivery.UsedAsync(slotDate, slotWindow, occupied.ScopeZoneId, ct), now);
        }

        orders.Add(order); // o evento OrderPlaced vai para a outbox NESTE SaveChanges
        await unitOfWork.SaveChangesAsync(ct);

        // A execução nasce com o pedido (D-006): entregar é um trabalho com vida própria e precisa existir antes de alguém agendar.
        // Mesma transação: se ela não puder nascer, o pedido não nasce (como no Nest).
        var fulfillment = await sender.Send(new EnsureFulfillmentForOrderCommand(
            order.Id.Value,
            order.DeliveryMethod == DeliveryMethod.Entrega ? FulfillmentMethods.Delivery : FulfillmentMethods.Pickup,
            [.. order.Items.Select(i => new FulfillmentLine(i.ProductId.ToString(), i.Name, i.Quantity))],
            new FulfillmentPromise(
                order.DeliveryDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                order.DeliveryWindow?.ToString().ToLowerInvariant(),
                string.IsNullOrEmpty(resolved.ZoneName) ? null : resolved.ZoneName,
                order.DeliveryFeeCents)), ct);
        if (fulfillment.IsFailure)
        {
            return fulfillment.Error;
        }

        foreach (var plan in plans)
        {
            var item = order.Items[plan.ItemIndex];
            var planned = await sender.Send(new PlanAssemblyJobCommand(order.Id.Value, plan.ItemIndex, item.VariantId, item.Name, item.Quantity,
                plan.VersionId, plan.Version, plan.Lines, order.DeliveryDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ct);
            if (planned.IsFailure)
            {
                return planned.Error;
            }
        }

        return true;
    }

    private static Result<GiftCard?> ResolveGiftCard(GiftCardInput? input, StoreSettings? settings)
    {
        if (input is null)
        {
            return (GiftCard?)null;
        }

        var message = input.Message;
        var from = input.From ?? string.Empty;
        var to = input.To ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input.TemplateId))
        {
            return new GiftCard(message, from, to);
        }

        if (settings is not null)
        {
            try
            {
                if (JsonNode.Parse(settings.GiftCardTemplatesJson) is JsonArray templates)
                {
                    foreach (var node in templates)
                    {
                        if (node is not JsonObject obj)
                        {
                            continue;
                        }

                        var id = obj["id"]?.GetValue<string>();
                        var active = obj["active"]?.GetValue<bool>() ?? false;
                        if (!active || !string.Equals(id, input.TemplateId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var box = obj["textBox"] as JsonObject;
                        if (box is null)
                        {
                            break;
                        }

                        var snapshot = new GiftCardTemplateSnapshot(
                            id!,
                            obj["name"]?.GetValue<string>() ?? string.Empty,
                            obj["frontImage"]?.GetValue<string>() ?? string.Empty,
                            obj["backImage"]?.GetValue<string>() ?? string.Empty,
                            obj["finish"]?.GetValue<string>() ?? "printed",
                            new GiftCardTextBox(
                                ReadDecimal(box["x"]),
                                ReadDecimal(box["y"]),
                                ReadDecimal(box["w"]),
                                ReadDecimal(box["h"])),
                            obj["inkColor"]?.GetValue<string>() ?? "#3b2a24",
                            ReadDecimal(obj["widthMm"], 100m),
                            ReadDecimal(obj["heightMm"], 140m));
                        return new GiftCard(message, from, to, snapshot);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return Error.Validation("VALIDATION_ERROR", "O modelo de cartão escolhido não está mais disponível. Escolha outro modelo.");
    }

    private static decimal ReadDecimal(JsonNode? node, decimal fallback = 0m)
    {
        if (node is not JsonValue v)
        {
            return fallback;
        }

        if (v.TryGetValue<decimal>(out var d))
        {
            return d;
        }

        if (v.TryGetValue<double>(out var f) && double.IsFinite(f))
        {
            return (decimal)f;
        }

        return fallback;
    }

    private static SubstitutionMode ParseSubstitution(string? value) => value switch
    {
        "exact" => SubstitutionMode.Exact,
        "preapproved" => SubstitutionMode.Preapproved,
        _ => SubstitutionMode.AskMe, // padrão: perguntar antes (nunca substituir em silêncio)
    };
}

/// <summary>Chaves determinísticas: a reserva do item N do pedido X é sempre a mesma.</summary>
public static class ReservationKeys
{
    public static string For(OrderId orderId, int itemIndex) => $"order:{orderId}:{itemIndex}";

    public static string Sale(OrderId orderId, int itemIndex) => $"sale:{orderId}:{itemIndex}";
}

/// <summary>
/// Preço DO CATÁLOGO e snapshot de cada item (RN-40, RN-43). Usado pelo checkout online e pelo
/// PDV: o cliente (ou o operador) nunca informa preço.
/// </summary>
public sealed class OrderItemPricer(ICatalogRepository catalog)
{
    public async Task<Result<List<OrderItem>>> PriceAsync(IReadOnlyList<OrderItemInput> requested, CancellationToken cancellationToken)
    {
        var items = new List<OrderItem>(requested.Count);
        foreach (var line in requested)
        {
            if (!Guid.TryParse(line.ProductId, out var productGuid) ||
                await catalog.GetProductAsync(new ProductId(productGuid), cancellationToken) is not { IsActive: true } product)
            {
                return OrderErrors.ProductUnavailable(line.ProductId ?? string.Empty);
            }

            long unitPrice = product.EffectivePrice.Cents;
            string? variantId = null, variantLabel = null, sku = string.IsNullOrEmpty(product.Sku) ? null : product.Sku;
            if (product.Variants.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(line.VariantLabel))
                {
                    return OrderErrors.VariantRequired(product.Name);
                }

                var variant = product.Variants.FirstOrDefault(v => string.Equals(v.Label, line.VariantLabel.Trim(), StringComparison.OrdinalIgnoreCase));
                if (variant is not { IsActive: true })
                {
                    return OrderErrors.VariantUnavailable(product.Name, line.VariantLabel);
                }

                (unitPrice, variantId, variantLabel, sku) = (variant.PriceCents, variant.Id.Value, variant.Label, variant.Sku ?? sku);
            }

            items.Add(new OrderItem(product.Id, variantId, variantLabel, product.Name, sku, unitPrice, product.CostCents ?? 0, line.Quantity));
        }

        return items;
    }

}
