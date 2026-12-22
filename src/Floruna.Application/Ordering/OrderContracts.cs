using System.Text.Json.Serialization;
using Floruna.Application.Catalog;
using Floruna.Domain.Delivery;
using Floruna.Domain.Ordering;

namespace Floruna.Application.Ordering;

// Formato do pedido no contrato do Nest (subconjunto implementado até a Fase 4).

public sealed record OrderItemResponse(
    string ProductId, string Name, string? VariantLabel, string? VariantId, string? Sku, long UnitPrice,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? UnitCost, int Quantity);

/// <summary>Rodada de aprovação do buquê (contrato do Nest: <c>bouquetPreviews</c> no pedido).</summary>
public sealed record BouquetPreviewResponse(
    string Id, string PhotoUrl, string StoreNote, string State, string SentAt, string ExpiresAt, string OnTimeout,
    string CustomerComment, string? DecidedAt, string DecidedBy, string SentBy)
{
    public static BouquetPreviewResponse From(BouquetPreview p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.PhotoUrl, p.StoreNote, BouquetPreviewContract.ToContract(p.State), CatalogMapping.Iso(p.SentAt),
            CatalogMapping.Iso(p.ExpiresAt), p.OnTimeout, p.CustomerComment, p.DecidedAt is { } at ? CatalogMapping.Iso(at) : null, p.DecidedBy, p.SentBy);
    }
}

public sealed record StatusHistoryResponse(string? From, string To, string At, string ActorRole, string Reason);

public sealed record OrderResponse(
    string Id,
    IReadOnlyList<OrderItemResponse> Items,
    long Subtotal,
    long Discount,
    long DeliveryFee,
    long GiftCardFee,
    long Total,
    string CustomerName,
    string CustomerPhone,
    string? CustomerEmail,
    string? CustomerId,
    string DeliveryMethod,
    DeliveryAddress? Address,
    string? DeliveryDate,
    string? DeliveryTimeWindow,
    GiftCard? GiftCard,
    string? CouponCode,
    string SubstitutionMode,
    string Status,
    IReadOnlyList<StatusHistoryResponse> StatusHistory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessToken,
    string PaymentStatus,
    string PaymentInitializationStatus,
    string? PaymentRail,
    string PixCode,
    string CreatedAt,
    string UpdatedAt,
    long TierDiscount,
    long CashbackUsed,
    string RefundStatus,
    long RefundedAmount)
{
    public string PaymentMethod { get; init; } = "pix";

    public string Origin { get; init; } = "online";

    /// <summary>Formas de pagamento do balcão (vazio no online).</summary>
    public IReadOnlyList<PosPaymentResponse> Payments { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CashSessionId { get; init; }

    /// <summary>Frete nacional (Melhor Envio) escolhido; ausente = entrega local ou retirada.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderShippingResponse? Shipping { get; init; }

    /// <summary>Nota fiscal do pedido; ausente = nunca pedida. Só nas leituras (<c>GET /orders</c> e <c>GET /orders/:id</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderFiscalResponse? Fiscal { get; init; }

    /// <summary>Trocas aplicadas (os itens continuam como foram vendidos).</summary>
    public IReadOnlyList<OrderSubstitution> Substitutions { get; init; } = [];

    /// <summary>Rodadas de aprovação do buquê, da mais antiga para a mais nova.</summary>
    public IReadOnlyList<BouquetPreviewResponse> BouquetPreviews { get; init; } = [];

    public IReadOnlyList<object> ExtraFields => [];

    /// <param name="internalView">Painel: inclui o custo unitário (margem).</param>
    /// <param name="accessToken">Só na resposta da criação.</param>
    public static OrderResponse From(Order o, bool internalView, string? accessToken = null)
    {
        ArgumentNullException.ThrowIfNull(o);
        return new OrderResponse(
            o.Id.ToString(),
            [.. o.Items.Select(i => new OrderItemResponse(i.ProductId.ToString(), i.Name, i.VariantLabel, i.VariantId, i.Sku, i.UnitPriceCents,
                internalView ? i.UnitCostCents : null, i.Quantity))],
            o.SubtotalCents, o.DiscountCents, o.DeliveryFeeCents, o.GiftCardFeeCents, o.TotalCents,
            o.Customer.Name, o.Customer.Phone, o.Customer.Email, o.CustomerId?.ToString(),
            o.DeliveryMethod.ToString().ToLowerInvariant(), o.Address,
            o.DeliveryDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            o.DeliveryWindow?.ToString().ToLowerInvariant(), o.GiftCard, o.CouponCode,
            o.SubstitutionMode switch { Domain.Ordering.SubstitutionMode.AskMe => "ask_me", var m => m.ToString().ToLowerInvariant() },
            OrderStatusContract.ToContract(o.Status),
            [.. o.History.Select(h => new StatusHistoryResponse(h.From is { } f ? OrderStatusContract.ToContract(f) : null,
                OrderStatusContract.ToContract(h.To), CatalogMapping.Iso(h.At), h.ActorRole, h.Reason))],
            accessToken,
            o.PaymentStatus,
            o.PaymentInitializationStatus,
            o.PaymentRail,
            o.PixCode,
            CatalogMapping.Iso(o.CreatedAt),
            CatalogMapping.Iso(o.UpdatedAt),
            o.TierDiscountCents,
            o.CashbackUsedCents,
            o.RefundStatus,
            o.RefundedAmountCents)
        {
            PaymentMethod = o.PaymentMethod,
            Origin = o.Origin,
            Payments = [.. o.Payments.Select(p => new PosPaymentResponse(p.Method, p.AmountCents))],
            CashSessionId = internalView ? o.CashSessionId?.ToString() : null,
            Shipping = o.Shipping is null ? null : OrderShippingResponse.From(o.Shipping, internalView),
            Substitutions = o.Substitutions,
            BouquetPreviews = [.. o.BouquetPreviews.Select(BouquetPreviewResponse.From)],
        };
    }
}

/// <summary>Situação da nota. <c>LastError</c> e <c>BuyerCnpj</c> só para a equipe; <c>HasXml</c> diz se já guardamos o arquivo.</summary>
public sealed record OrderFiscalResponse(
    string DocType, string Status, string Chave, string Numero, string Serie, string Protocolo, string DanfeUrl, bool HasXml, string? RequestedAt, string? AuthorizedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BuyerCnpj { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastError { get; init; }
}

public sealed record PosPaymentResponse(string Method, long Amount);

public sealed record OrderEnvelope(OrderResponse Order);

public sealed record OrderPage(IReadOnlyList<OrderResponse> Orders, int Total, int Page, int Limit, int Pages);

public sealed record OrderItemInput(string? ProductId, int Quantity, string? VariantLabel);

public sealed record GiftCardInput(string Message, string? From = null, string? To = null, string? TemplateId = null);

/// <summary>
/// Frete nacional escolhido no checkout: o <c>serviceId</c> que a cotação devolveu (ou <c>fallback</c> para a contingência) e o
/// CPF/CNPJ do destinatário. O valor NÃO vem do cliente: o servidor recota e só aceita uma opção que a cotação ainda oferece.
/// </summary>
public sealed record ShippingChoiceInput(string? ServiceId, string? Document);

/// <summary>O frete nacional do pedido, como a vitrine e o painel o veem.</summary>
public sealed record OrderShippingResponse(
    string Provider, string ServiceId, string ServiceName, string Carrier, long Price, int CarrierDays, int EstimatedDays, string Label, string LabelStatus, string TrackingCode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientDocument { get; init; }

    /// <summary>Página de impressão da etiqueta (tem o endereço do destinatário): só a equipe.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LabelUrl { get; init; }

    public static OrderShippingResponse From(OrderShipping s, bool internalView)
    {
        ArgumentNullException.ThrowIfNull(s);
        var label = s.Provider == ShippingProviders.Fallback ? "Frete a combinar" : $"Melhor Envio · {s.ServiceName}";
        return new(s.Provider, s.ServiceId, s.ServiceName, s.Carrier, s.PriceCents, s.CarrierDays, s.EstimatedDays, label, s.LabelStatus, s.TrackingCode)
        {
            // CPF/CNPJ é dado pessoal: só a equipe vê (para a etiqueta); a página pública do pedido não.
            RecipientDocument = internalView ? s.RecipientDocument : null,
            LabelUrl = internalView && s.LabelUrl.Length > 0 ? s.LabelUrl : null,
        };
    }
}

public sealed record CheckoutInput(
    string? IdempotencyKey,
    string? CustomerName,
    string? CustomerPhone,
    string? CustomerEmail,
    IReadOnlyList<OrderItemInput>? Items,
    string? DeliveryMethod,
    DeliveryAddress? Address,
    string? DeliveryDate,
    string? DeliveryTimeWindow,
    GiftCardInput? GiftCard,
    string? CouponCode,
    string? SubstitutionMode,
    long? UseCashback = null,
    ShippingChoiceInput? Shipping = null,
    string? BuyerDocument = null);

public sealed record OrderListFilter(string? Status, string? Search, long? MinTotal, long? MaxTotal, int Page, int Limit);

/// <summary>Leituras de pedidos (lado Q do CQRS).</summary>
public interface IOrderQueries
{
    Task<OrderPage> ListAsync(OrderListFilter filter, Guid? customerId, CancellationToken cancellationToken);

    /// <summary>Nota de cada pedido da lista (só os que têm).</summary>
    Task<IReadOnlyDictionary<Guid, OrderFiscalResponse>> FiscalOfAsync(IReadOnlyCollection<Guid> orderIds, bool internalView, CancellationToken cancellationToken);

    /// <summary>Todos os pedidos da loja, do mais recente ao mais antigo, lidos em lotes (exportação com memória limitada).</summary>
    IAsyncEnumerable<OrderResponse> StreamAllAsync(CancellationToken cancellationToken);
}

public static class DeliveryMethodContract
{
    public static DeliveryMethod? Parse(string? value) => value switch
    {
        null or "entrega" => DeliveryMethod.Entrega,
        "retirada" => DeliveryMethod.Retirada,
        _ => null,
    };
}
