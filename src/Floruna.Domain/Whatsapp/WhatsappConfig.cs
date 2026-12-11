using Floruna.SharedKernel;

namespace Floruna.Domain.Whatsapp;

/// <summary>Mensagens iniciadas pela loja exigem template aprovado pela Meta (contrato com o front).</summary>
public static class WhatsappTemplateKeys
{
    public static readonly IReadOnlyList<string> All = ["orderConfirmed", "paymentApproved", "outForDelivery", "delivered"];
}

/// <summary>Nome do template aprovado na Meta (não o texto: ele mora lá).</summary>
public sealed record WhatsappTemplateRef(string Key, string Name);

public static class WhatsappErrors
{
    public static readonly Error MissingCredentials = Error.Validation("VALIDATION_ERROR", "Informe WABA, número e token antes de ativar o canal.");

    public static readonly Error NumberTaken = Error.Conflict("CONFLICT", "Este número já está vinculado a outra loja.");
}

/// <summary>Campos ausentes (null) não mudam; o token chega já cifrado.</summary>
public sealed record WhatsappConfigPatch(
    string? WabaId, string? PhoneNumberId, string? DisplayNumber, IReadOnlyList<WhatsappTemplateRef>? Templates, string? EncryptedAccessToken, bool? Active);

/// <summary>
/// Configuração do canal WhatsApp da loja (uma por loja). O core é a fonte da verdade da credencial: o token fica
/// CIFRADO e nunca é devolvido; a tela só sabe se ele existe.
/// </summary>
public sealed class WhatsappConfig : Entity<Guid>, ITenantOwned
{
    public const int MaxWabaId = 60;
    public const int MaxPhoneNumberId = 60;
    public const int MaxDisplayNumber = 30;
    public const int MaxTemplateName = 120;

    private readonly List<WhatsappTemplateRef> _templates = [];

    private WhatsappConfig()
        : base(Guid.Empty)
    {
        WabaId = DisplayNumber = AccessTokenEncrypted = string.Empty;
    }

    private WhatsappConfig(TenantId tenantId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        WabaId = DisplayNumber = AccessTokenEncrypted = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string WabaId { get; private set; }

    /// <summary>Chave de roteamento da Meta. Fica null (não vazio) enquanto a loja não configurou: o índice único ignora quem ainda não entrou.</summary>
    public string? PhoneNumberId { get; private set; }

    /// <summary>Número como o cliente o vê. Só apresentação.</summary>
    public string DisplayNumber { get; private set; }

    public string AccessTokenEncrypted { get; private set; }

    public IReadOnlyList<WhatsappTemplateRef> Templates => _templates.AsReadOnly();

    /// <summary>Opt-in da loja. Desligado é o estado inicial de todas.</summary>
    public bool Active { get; private set; }

    public bool HasAccessToken => AccessTokenEncrypted.Length > 0;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static WhatsappConfig CreateEmpty(TenantId tenantId, DateTimeOffset now) => new(tenantId, now);

    /// <summary>Aplica o patch e valida o resultado: ativar sem credencial produziria conversa que nunca responde.</summary>
    public Result Apply(WhatsappConfigPatch patch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.WabaId is not null)
        {
            WabaId = patch.WabaId.Trim();
        }

        if (patch.PhoneNumberId is not null)
        {
            var phone = patch.PhoneNumberId.Trim();
            PhoneNumberId = phone.Length == 0 ? null : phone;
        }

        if (patch.DisplayNumber is not null)
        {
            DisplayNumber = patch.DisplayNumber.Trim();
        }

        if (patch.Templates is not null)
        {
            _templates.Clear();
            _templates.AddRange(patch.Templates.Select(t => new WhatsappTemplateRef(t.Key, t.Name.Trim())));
        }

        if (patch.EncryptedAccessToken is not null)
        {
            AccessTokenEncrypted = patch.EncryptedAccessToken;
        }

        if (patch.Active is { } active)
        {
            Active = active;
        }

        UpdatedAt = now;
        return Active && (WabaId.Length == 0 || PhoneNumberId is null || !HasAccessToken) ? WhatsappErrors.MissingCredentials : Result.Success();
    }
}

public static class ConversationStates
{
    public const string Open = "open";

    /// <summary>Um humano assumiu; o robô não responde mais sozinho.</summary>
    public const string HandedOff = "handed_off";

    public static readonly IReadOnlyList<string> All = [Open, HandedOff];
}

public static class ConsentStates
{
    public const string Unknown = "unknown";
    public const string Granted = "granted";
    public const string Denied = "denied";
}

/// <summary>
/// Referência de conversa: o core NÃO guarda mensagem, só que existe uma conversa, de quem, por qual número da loja, se
/// há consentimento e se um humano assumiu. O conteúdo fica no serviço do canal. As escritas vêm desse serviço (rotas internas,
/// fora desta rodada); aqui o painel só lê.
/// </summary>
public sealed class ConversationRef : Entity<Guid>, ITenantOwned
{
    private ConversationRef()
        : base(Guid.Empty)
    {
        Channel = "whatsapp";
        ExternalId = PhoneNumberId = HandoffReason = ConsentSource = string.Empty;
        State = ConversationStates.Open;
        Consent = ConsentStates.Unknown;
    }

    private ConversationRef(TenantId tenantId, string externalId, string phoneNumberId, string? externalConversationId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Channel = "whatsapp";
        ExternalId = externalId;
        PhoneNumberId = phoneNumberId;
        ExternalConversationId = externalConversationId;
        State = ConversationStates.Open;
        Consent = ConsentStates.Unknown;
        ConsentSource = HandoffReason = string.Empty;
        StartedAt = now;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Channel { get; private set; }

    /// <summary>Identidade do contato no canal (o waId).</summary>
    public string ExternalId { get; private set; }

    public string PhoneNumberId { get; private set; }

    public string? ExternalConversationId { get; private set; }

    public string State { get; private set; }

    public string Consent { get; private set; }

    public DateTimeOffset? ConsentAt { get; private set; }

    public string ConsentSource { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? LastInboundAt { get; private set; }

    public DateTimeOffset? HandedOffAt { get; private set; }

    public string HandoffReason { get; private set; }

    public Guid? CustomerId { get; private set; }

    public Guid? LastOrderId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ConversationRef Open(TenantId tenantId, string externalId, string phoneNumberId, string? externalConversationId, DateTimeOffset now) =>
        new(tenantId, externalId, phoneNumberId, externalConversationId, now);

    public void HandOffToHuman(string reason, DateTimeOffset now)
    {
        State = ConversationStates.HandedOff;
        HandedOffAt = now;
        HandoffReason = reason.Length > 200 ? reason[..200] : reason;
        UpdatedAt = now;
    }
}
