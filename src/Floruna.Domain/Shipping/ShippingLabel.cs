using Floruna.SharedKernel;

namespace Floruna.Domain.Shipping;

public static class ShippingLabelStatuses
{
    /// <summary>Entrou no carrinho do Melhor Envio (ainda não pago).</summary>
    public const string Carted = "carted";

    /// <summary>Paga com o saldo da carteira do lojista.</summary>
    public const string Purchased = "purchased";

    /// <summary>Gerada: tem código de rastreio e pode ser impressa.</summary>
    public const string Generated = "generated";

    public const string Cancelled = "cancelled";
}

public static class ShippingLabelErrors
{
    public static readonly Error OrderNotFound = Error.NotFound("NOT_FOUND", "Pedido não encontrado.");

    public static readonly Error NotMelhorEnvio = Error.Conflict("SHIPPING_NOT_MELHOR_ENVIO", "Este pedido não usa o frete do Melhor Envio.");

    public static readonly Error OrderNotReady = Error.Conflict("SHIPPING_ORDER_NOT_READY", "A etiqueta só pode ser gerada para pedido confirmado ou em preparo.");

    public static readonly Error NoLabel = Error.NotFound("NOT_FOUND", "Este pedido ainda não tem etiqueta.");

    public static readonly Error RecipientDocumentMissing = Error.Conflict("SHIPPING_DOCUMENT_MISSING", "O pedido não tem o CPF/CNPJ do destinatário, exigido pela transportadora.");

    public static readonly Error PackageUnknown = Error.Conflict("SHIPPING_PACKAGE_UNKNOWN", "Não foi possível montar a embalagem: cadastre peso e medidas dos produtos ou a embalagem padrão.");

    public static readonly Error SettingsIncomplete = Error.Conflict("SHIPPING_SETTINGS_INCOMPLETE", "Complete a configuração de frete (remetente e embalagem padrão) antes de gerar etiquetas.");

    public static readonly Error InvoiceRequired = Error.Validation(
        "VALIDATION_ERROR", "Informe a chave da NF-e: a loja está configurada para envio comercial.", ["Informe a chave da NF-e: a loja está configurada para envio comercial."]);

    public static readonly Error CannotCancel = Error.Conflict("SHIPPING_LABEL_CANNOT_CANCEL", "Esta etiqueta não pode mais ser cancelada.");
}

/// <summary>
/// Etiqueta de um pedido no Melhor Envio, com a ETAPA em que está. Cada passo externo (carrinho, compra, geração) é gravado
/// assim que dá certo, então repetir depois de uma falha RETOMA da etapa seguinte e nunca compra a mesma etiqueta duas vezes.
/// Uma por pedido (reaproveitada se for cancelada e gerada de novo).
/// </summary>
public sealed class ShippingLabel : Entity<Guid>, ITenantOwned
{
    private ShippingLabel()
        : this(Guid.Empty)
    {
    }

    private ShippingLabel(Guid id)
        : base(id)
    {
        Status = ShippingLabelStatuses.Carted;
        MelhorEnvioOrderId = Protocol = TrackingCode = ShipmentStatus = LastError = string.Empty;
    }

    private ShippingLabel(TenantId tenantId, Guid orderId, DateTimeOffset now)
        : this(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        OrderId = orderId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public string Status { get; private set; }

    /// <summary>ID do envio no carrinho do Melhor Envio (UUID).</summary>
    public string MelhorEnvioOrderId { get; private set; }

    /// <summary>Protocolo legível (ORD-...).</summary>
    public string Protocol { get; private set; }

    /// <summary>Tarifa que o Melhor Envio cobrou do lojista (pode diferir da cotada ao comprador).</summary>
    public long PriceCents { get; private set; }

    public string TrackingCode { get; private set; }

    /// <summary>Situação do envio informada pelo Melhor Envio (<c>posted</c>, <c>delivered</c>...), como vier.</summary>
    public string ShipmentStatus { get; private set; }

    /// <summary>Último erro de um passo externo (para o painel explicar por que parou); vazio quando tudo certo.</summary>
    public string LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool CanCancel => Status is ShippingLabelStatuses.Carted or ShippingLabelStatuses.Purchased or ShippingLabelStatuses.Generated
        && ShipmentStatus is not ("posted" or "delivered");

    public static ShippingLabel Start(TenantId tenantId, Guid orderId, string melhorEnvioOrderId, string protocol, long priceCents, DateTimeOffset now) =>
        new ShippingLabel(tenantId, orderId, now).Carted(melhorEnvioOrderId, protocol, priceCents, now);

    /// <summary>Novo ciclo depois de um cancelamento (o registro é reaproveitado).</summary>
    public ShippingLabel Restart(string melhorEnvioOrderId, string protocol, long priceCents, DateTimeOffset now)
    {
        TrackingCode = ShipmentStatus = string.Empty;
        return Carted(melhorEnvioOrderId, protocol, priceCents, now);
    }

    public void MarkPurchased(DateTimeOffset now)
    {
        Status = ShippingLabelStatuses.Purchased;
        LastError = string.Empty;
        UpdatedAt = now;
    }

    public void MarkGenerated(DateTimeOffset now)
    {
        Status = ShippingLabelStatuses.Generated;
        LastError = string.Empty;
        UpdatedAt = now;
    }

    public void RecordTracking(string trackingCode, string shipmentStatus, DateTimeOffset now)
    {
        TrackingCode = trackingCode.Length > 0 ? trackingCode : TrackingCode;
        ShipmentStatus = shipmentStatus.Length > 0 ? shipmentStatus : ShipmentStatus;
        UpdatedAt = now;
    }

    public void MarkCancelled(DateTimeOffset now)
    {
        Status = ShippingLabelStatuses.Cancelled;
        LastError = string.Empty;
        UpdatedAt = now;
    }

    public void RecordFailure(string message, DateTimeOffset now)
    {
        LastError = message.Length > 300 ? message[..300] : message;
        UpdatedAt = now;
    }

    private ShippingLabel Carted(string melhorEnvioOrderId, string protocol, long priceCents, DateTimeOffset now)
    {
        Status = ShippingLabelStatuses.Carted;
        MelhorEnvioOrderId = melhorEnvioOrderId;
        Protocol = protocol;
        PriceCents = priceCents;
        LastError = string.Empty;
        UpdatedAt = now;
        return this;
    }
}

public interface IShippingLabelRepository
{
    /// <summary>Etiqueta do pedido, rastreada (null = ainda não gerada).</summary>
    Task<ShippingLabel?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    void Add(ShippingLabel label);
}
