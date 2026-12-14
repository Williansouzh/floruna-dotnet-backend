using Floruna.SharedKernel;

namespace Floruna.Domain.Shipping;

/// <summary>O que fazer quando o Melhor Envio não responde no checkout (a venda nunca trava).</summary>
public static class ShippingFallbackModes
{
    /// <summary>Aplica a taxa de entrega padrão das Configurações da loja.</summary>
    public const string FlatRate = "flat_rate";

    /// <summary>Não cobra frete e mostra a mensagem configurada: o valor é combinado depois.</summary>
    public const string Message = "message";

    public static readonly IReadOnlyList<string> All = [FlatRate, Message];
}

/// <summary>Quando o CEP cai numa zona local ativa: mostra também o Melhor Envio ou só a entrega local.</summary>
public static class LocalZonePriorities
{
    public const string Both = "both";

    public const string LocalOnly = "local_only";

    public static readonly IReadOnlyList<string> All = [Both, LocalOnly];
}

public static class ShippingErrors
{
    /// <summary>Código estável do erro de cadastro incompleto: a configuração é gravada desativada e o painel mostra a lista.</summary>
    public const string IncompleteCode = "SHIPPING_INCOMPLETE";

    public static readonly Error InvalidDocument = Error.Validation("VALIDATION_ERROR", "CPF ou CNPJ do remetente inválido.", ["CPF ou CNPJ do remetente inválido."]);

    public static Error Incomplete(IReadOnlyList<string> missing) => Error.Validation(
        IncompleteCode, "Falta preencher para ativar o frete: " + string.Join(", ", missing) + ".", missing);
}

/// <summary>Dados de entrada do remetente/origem já normalizados pela aplicação.</summary>
public sealed record ShippingSettingsInput(
    bool Enabled,
    string OriginZip,
    string SenderName,
    string SenderEmail,
    string SenderPhone,
    string SenderDocument,
    string Street,
    string Number,
    string Complement,
    string Neighborhood,
    string City,
    string State,
    int ExtraProductionDays,
    ShippingPackage DefaultPackage,
    IReadOnlyList<string> EnabledServices,
    string FallbackMode,
    string FallbackMessage,
    string LocalZonePriority,
    bool NonCommercial = true);

/// <summary>
/// Configuração de frete nacional da loja (uma por loja). Guarda a ORIGEM do envio, o prazo de produção,
/// a embalagem de contingência e as regras de convivência com a entrega local. A conexão OAuth com o
/// Melhor Envio (token cifrado) entra na Fase 1b, em tabela própria: segredo e preferência têm ciclos de vida diferentes.
/// </summary>
public sealed class ShippingSettings : Entity<Guid>, ITenantOwned
{
    public const int MaxExtraProductionDays = 30;

    public const string DefaultFallbackMessage = "Não conseguimos calcular o frete agora. Finalize o pedido e combinamos o valor com você.";

    private ShippingSettings()
        : this(Guid.Empty)
    {
    }

    private ShippingSettings(Guid id)
        : base(id)
    {
        OriginZip = SenderName = SenderEmail = SenderPhone = SenderDocument = string.Empty;
        Street = Number = Complement = Neighborhood = City = State = string.Empty;
        DefaultPackage = ShippingPackage.Empty;
        EnabledServices = [];
        FallbackMode = ShippingFallbackModes.FlatRate;
        FallbackMessage = DefaultFallbackMessage;
        LocalZonePriority = LocalZonePriorities.Both;
    }

    private ShippingSettings(TenantId tenantId, DateTimeOffset now)
        : this(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public bool Enabled { get; private set; }

    /// <summary>CEP de postagem, só dígitos.</summary>
    public string OriginZip { get; private set; }

    public string SenderName { get; private set; }

    public string SenderEmail { get; private set; }

    public string SenderPhone { get; private set; }

    /// <summary>CPF ou CNPJ do remetente, só dígitos.</summary>
    public string SenderDocument { get; private set; }

    public string Street { get; private set; }

    public string Number { get; private set; }

    public string Complement { get; private set; }

    public string Neighborhood { get; private set; }

    public string City { get; private set; }

    public string State { get; private set; }

    /// <summary>Dias úteis que a loja leva para montar e embalar; somados ao prazo da transportadora.</summary>
    public int ExtraProductionDays { get; private set; }

    /// <summary>Usada para produto sem medidas próprias.</summary>
    public ShippingPackage DefaultPackage { get; private set; }

    /// <summary>IDs de serviço do Melhor Envio que a loja oferece. Vazio = todos os retornados.</summary>
    public List<string> EnabledServices { get; private set; }

    public string FallbackMode { get; private set; }

    public string FallbackMessage { get; private set; }

    public string LocalZonePriority { get; private set; }

    /// <summary>
    /// <c>true</c> (padrão): envio sem nota fiscal, com declaração de conteúdo. <c>false</c>: o envio é comercial e cada etiqueta
    /// precisa da chave da NF-e. Floricultura de venda direta ao consumidor costuma enviar com declaração de conteúdo.
    /// </summary>
    public bool NonCommercial { get; private set; } = true;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ShippingSettings CreateEmpty(TenantId tenantId, DateTimeOffset now) => new(tenantId, now);

    /// <summary>O que ainda falta para a cotação funcionar (vazio = pronta).</summary>
    public IReadOnlyList<string> Readiness()
    {
        var missing = new List<string>();
        if (OriginZip.Length != 8)
        {
            missing.Add("CEP de origem");
        }

        if (SenderName.Length == 0)
        {
            missing.Add("nome do remetente");
        }

        if (!TaxDocument.IsValid(SenderDocument))
        {
            missing.Add("CPF ou CNPJ do remetente");
        }

        if (Street.Length == 0 || Number.Length == 0 || Neighborhood.Length == 0 || City.Length == 0 || State.Length != 2)
        {
            missing.Add("endereço completo do remetente");
        }

        if (!DefaultPackage.IsComplete)
        {
            missing.Add("embalagem padrão (peso e medidas)");
        }

        return missing;
    }

    /// <summary>Grava a configuração. Ativar com cadastro incompleto é recusado (a loja continua desativada).</summary>
    public Result Apply(ShippingSettingsInput input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.SenderDocument.Length > 0 && !TaxDocument.IsValid(input.SenderDocument))
        {
            return ShippingErrors.InvalidDocument;
        }

        var package = input.DefaultPackage.Validate();
        if (package.IsFailure)
        {
            return package.Error;
        }

        OriginZip = input.OriginZip;
        SenderName = input.SenderName.Trim();
        SenderEmail = input.SenderEmail.Trim();
        SenderPhone = new string([.. input.SenderPhone.Where(char.IsAsciiDigit)]);
        SenderDocument = input.SenderDocument;
        Street = input.Street.Trim();
        Number = input.Number.Trim();
        Complement = input.Complement.Trim();
        Neighborhood = input.Neighborhood.Trim();
        City = input.City.Trim();
        State = input.State.Trim().ToUpperInvariant();
        ExtraProductionDays = Math.Clamp(input.ExtraProductionDays, 0, MaxExtraProductionDays);
        DefaultPackage = input.DefaultPackage;
        EnabledServices = [.. input.EnabledServices.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct()];
        FallbackMode = input.FallbackMode;
        FallbackMessage = input.FallbackMessage.Trim().Length == 0 ? DefaultFallbackMessage : input.FallbackMessage.Trim();
        LocalZonePriority = input.LocalZonePriority;
        NonCommercial = input.NonCommercial;
        UpdatedAt = now;

        var missing = Readiness();
        if (input.Enabled && missing.Count > 0)
        {
            Enabled = false;
            return ShippingErrors.Incomplete(missing);
        }

        Enabled = input.Enabled;
        return Result.Success();
    }
}

public interface IShippingSettingsRepository
{
    /// <summary>Configuração da loja atual, rastreada (null = nunca configurou).</summary>
    Task<ShippingSettings?> GetAsync(CancellationToken cancellationToken);

    void Add(ShippingSettings settings);
}
