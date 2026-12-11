using Floruna.SharedKernel;

namespace Floruna.Domain.Settings;

/// <summary>
/// Configuração da loja que a vitrine lê em TODA página (<c>GET /settings</c>): tema, seções da home,
/// contato, regras de checkout. Uma por loja (índice único em <c>tenant_id</c>).
/// </summary>
/// <remarks>
/// Os blocos de aparência (tema, seções, temas salvos, campos de pedido, mensagens) são DOCUMENTOS JSON:
/// o contrato do Nest tem dezenas de campos de apresentação que mudam com o front, e nenhum é consultado
/// por SQL. Dinheiro fica em colunas, em centavos. Os campos de pagamento ficam em <c>PaymentSettings</c>
/// (o token é cifrado lá) e o arranjo do dia (produto e hora de corte) em <c>StorefrontSettings</c> da vitrine:
/// cada dado tem UMA fonte, e a resposta compõe as três.
/// </remarks>
public sealed class StoreSettings : Entity<Guid>, ITenantOwned
{
    public const long DefaultGiftCardPriceCents = 590;
    public const int DefaultBouquetWindowMinutes = 10;

    private StoreSettings()
        : this(Guid.Empty)
    {
    }

    private StoreSettings(Guid id)
        : base(id)
    {
        AlertEmails = string.Empty;
        WhatsappNumber = string.Empty;
        BouquetApprovalOnTimeout = "ship";
        InventorySourceOfTruth = "product";
        ThemeJson = "{}";
        HomeSectionsJson = "[]";
        SavedThemesJson = "[]";
        OrderFieldsJson = "[]";
        MessageTemplatesJson = "[]";
        GiftCardTemplatesJson = "[]";
    }

    private StoreSettings(TenantId tenantId, DateTimeOffset now)
        : this(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        GiftCardPriceCents = DefaultGiftCardPriceCents;
        BouquetApprovalWindowMinutes = DefaultBouquetWindowMinutes;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public long GiftCardPriceCents { get; private set; }

    public long DeliveryFeeCents { get; private set; }

    /// <summary>E-mails dos admins para alertas, separados por vírgula. NUNCA sai na leitura pública.</summary>
    public string AlertEmails { get; private set; }

    public bool CheckoutStrictWorkflow { get; private set; }

    public bool AssemblyQueueEnabled { get; private set; }

    public bool BouquetApprovalEnabled { get; private set; }

    public int BouquetApprovalWindowMinutes { get; private set; }

    /// <summary><c>ship</c> segue sem resposta; <c>hold</c> espera a loja liberar.</summary>
    public string BouquetApprovalOnTimeout { get; private set; }

    public string WhatsappNumber { get; private set; }

    /// <summary><c>product</c> (saldo no produto) ou <c>balance</c> (projeção + reservas).</summary>
    public string InventorySourceOfTruth { get; private set; }

    /// <summary>Apenas as chaves que a loja personalizou; o que falta é completado com os padrões na leitura.</summary>
    public string ThemeJson { get; private set; }

    public string HomeSectionsJson { get; private set; }

    public string SavedThemesJson { get; private set; }

    public string OrderFieldsJson { get; private set; }

    public string MessageTemplatesJson { get; private set; }

    /// <summary>Modelos de cartão do checkout (foto da frente e do verso, área da mensagem). Vazio = cartão só com texto.</summary>
    public string GiftCardTemplatesJson { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static StoreSettings For(TenantId tenantId, DateTimeOffset now) => new(tenantId, now);

    /// <summary>Atualização parcial dos escalares: <c>null</c> = não mexer (semântica do PUT do Nest).</summary>
    public void UpdateScalars(StoreSettingsPatch patch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        GiftCardPriceCents = patch.GiftCardPriceCents ?? GiftCardPriceCents;
        DeliveryFeeCents = patch.DeliveryFeeCents ?? DeliveryFeeCents;
        AlertEmails = patch.AlertEmails ?? AlertEmails;
        CheckoutStrictWorkflow = patch.CheckoutStrictWorkflow ?? CheckoutStrictWorkflow;
        AssemblyQueueEnabled = patch.AssemblyQueueEnabled ?? AssemblyQueueEnabled;
        BouquetApprovalEnabled = patch.BouquetApprovalEnabled ?? BouquetApprovalEnabled;
        BouquetApprovalWindowMinutes = patch.BouquetApprovalWindowMinutes ?? BouquetApprovalWindowMinutes;
        BouquetApprovalOnTimeout = patch.BouquetApprovalOnTimeout ?? BouquetApprovalOnTimeout;
        WhatsappNumber = patch.WhatsappNumber ?? WhatsappNumber;
        InventorySourceOfTruth = patch.InventorySourceOfTruth ?? InventorySourceOfTruth;
        UpdatedAt = now;
    }

    /// <summary>Documentos já validados e normalizados pela aplicação. <c>null</c> = não mexer.</summary>
    public void UpdateDocuments(string? themeJson, string? homeSectionsJson, string? savedThemesJson, string? orderFieldsJson, string? messageTemplatesJson, DateTimeOffset now)
    {
        ThemeJson = themeJson ?? ThemeJson;
        HomeSectionsJson = homeSectionsJson ?? HomeSectionsJson;
        SavedThemesJson = savedThemesJson ?? SavedThemesJson;
        OrderFieldsJson = orderFieldsJson ?? OrderFieldsJson;
        MessageTemplatesJson = messageTemplatesJson ?? MessageTemplatesJson;
        UpdatedAt = now;
    }

    /// <summary>Substitui a lista inteira, já validada e normalizada pela aplicação.</summary>
    public void ReplaceGiftCardTemplates(string giftCardTemplatesJson, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(giftCardTemplatesJson);
        GiftCardTemplatesJson = giftCardTemplatesJson;
        UpdatedAt = now;
    }
}

/// <summary>Escalares do PUT /settings. Tudo opcional.</summary>
public sealed record StoreSettingsPatch(
    long? GiftCardPriceCents = null,
    long? DeliveryFeeCents = null,
    string? AlertEmails = null,
    bool? CheckoutStrictWorkflow = null,
    bool? AssemblyQueueEnabled = null,
    bool? BouquetApprovalEnabled = null,
    int? BouquetApprovalWindowMinutes = null,
    string? BouquetApprovalOnTimeout = null,
    string? WhatsappNumber = null,
    string? InventorySourceOfTruth = null);

public interface IStoreSettingsRepository
{
    void Add(StoreSettings settings);

    /// <summary>Configuração da loja atual (filtrada pelo tenant na infraestrutura).</summary>
    Task<StoreSettings?> GetAsync(CancellationToken cancellationToken);
}
