using Floruna.SharedKernel;

namespace Floruna.Domain.Fiscal;

public static class FiscalEnvironments
{
    public const string Homologacao = "homologacao";
    public const string Producao = "producao";

    public static readonly IReadOnlyList<string> All = [Homologacao, Producao];
}

public static class TaxRegimes
{
    public static readonly IReadOnlyList<string> All = ["simples", "mei", "normal"];
}

public static class FiscalDocTypes
{
    public const string Nfce = "nfce";
    public const string Nfe = "nfe";

    public static readonly IReadOnlyList<string> All = [Nfce, Nfe];
}

public static class FiscalStatuses
{
    public const string NaoFiscal = "nao_fiscal";
    public const string Pendente = "pendente";
    public const string Autorizada = "autorizada";
    public const string Rejeitada = "rejeitada";
    public const string Cancelada = "cancelada";
}

public static class FiscalErrors
{
    public static readonly Error DraftInProduction = Error.Validation("VALIDATION_ERROR", "Desative o modo rascunho antes de selecionar produção.");

    public static readonly Error PlanRequired = Error.Forbidden("PLAN_UPGRADE_REQUIRED", "Emissão fiscal está disponível no plano Profissional.");

    public static readonly Error OrderNotFound = Error.Validation("VALIDATION_ERROR", "Pedido não encontrado.");

    public static readonly Error OrderNotPaid = Error.Validation("VALIDATION_ERROR", "O pedido ainda não está pago.");

    public static readonly Error BuyerDocumentRequired = Error.Validation("VALIDATION_ERROR", "Informe o CPF ou CNPJ de quem compra para a nota fiscal.");

    public static readonly Error ReasonTooShort = Error.Validation("VALIDATION_ERROR", "Informe um motivo com ao menos 15 caracteres.");

    public static readonly Error NoAuthorizedDocument = Error.Validation("VALIDATION_ERROR", "Documento fiscal autorizado não encontrado.");

    public static readonly Error GoodsAlreadyLeft = Error.Validation("VALIDATION_ERROR", "O pedido já saiu para entrega, e a NF-e não pode mais ser cancelada. Consulte o contador sobre a nota de devolução.");

    public static Error CancelWindowExpired(string window) => Error.Validation("VALIDATION_ERROR", $"A janela de {window} para cancelamento expirou. Consulte o contador.");

    public static readonly Error XmlNotStored = Error.NotFound("NOT_FOUND", "O XML desta nota ainda não foi recebido do provedor.");

    public static readonly Error DanfeUnavailable = Error.NotFound("NOT_FOUND", "Este pedido não tem nota fiscal autorizada para imprimir.");

    public static readonly Error InvalidMonth = Error.Validation("VALIDATION_ERROR", "Informe o mês no formato AAAA-MM.");

    public static readonly Error NoNotesInMonth = Error.NotFound("NOT_FOUND", "Nenhuma nota fiscal autorizada neste mês.");

    public static Error Incomplete(IEnumerable<string> missing) => Error.Validation("VALIDATION_ERROR", $"Configuração fiscal incompleta: {string.Join("; ", missing)}");
}

/// <summary>Dados do perfil sem os segredos (esses chegam já cifrados). Null = não mudou.</summary>
public sealed record FiscalProfileInput(
    bool Enabled, bool DraftMode, string Environment, string Cnpj, string RazaoSocial, string InscricaoEstadual, string Regime, string CscId, string? ProviderRef,
    string DocTypeDefault, bool PdvFiscalDefault, string Street, string Number, string? Complement, string Neighborhood, string City, string State, string ZipCode);

/// <summary>
/// De onde a numeração continua, para a loja que já emitia em outro sistema. Próximo número 0 = não informado: o provedor numera sozinho.
/// </summary>
public sealed record FiscalNumbering(int NfceSeries, int NfceNextNumber, int NfeSeries, int NfeNextNumber)
{
    /// <summary>Séries acima desta são reservadas pela SEFAZ.</summary>
    public const int MaxSeries = 889;

    public const int MaxNumber = 999_999_999;

    public static readonly FiscalNumbering Default = new(1, 0, 1, 0);
}

/// <summary>Segredos já cifrados: null mantém o que está guardado.</summary>
public sealed record FiscalSecrets(string? CertificateA1, string? CertificatePassword, string? Csc);

/// <summary>
/// Perfil fiscal da loja (um por loja). Certificado A1, senha do certificado e CSC ficam CIFRADOS e nunca saem: a tela só
/// sabe se existem. Habilitar com cadastro incompleto é recusado e deixa o perfil desabilitado.
/// </summary>
public sealed class FiscalProfile : Entity<Guid>, ITenantOwned
{
    private FiscalProfile()
        : base(Guid.Empty)
    {
        Environment = FiscalEnvironments.Homologacao;
        DocTypeDefault = FiscalDocTypes.Nfce;
        DraftMode = true;
        Cnpj = RazaoSocial = InscricaoEstadual = Regime = CertificateA1 = CertificatePassword = Csc = CscId = ProviderRef = string.Empty;
        Street = Number = Complement = Neighborhood = City = State = ZipCode = string.Empty;
    }

    private FiscalProfile(TenantId tenantId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        Environment = FiscalEnvironments.Homologacao;
        DocTypeDefault = FiscalDocTypes.Nfce;
        DraftMode = true;
        Cnpj = RazaoSocial = InscricaoEstadual = Regime = CertificateA1 = CertificatePassword = Csc = CscId = ProviderRef = string.Empty;
        Street = Number = Complement = Neighborhood = City = State = ZipCode = string.Empty;
        TenantId = tenantId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public bool Enabled { get; private set; }

    /// <summary>Rascunho: monta e valida, mas não transmite nada ao provedor.</summary>
    public bool DraftMode { get; private set; }

    public string Environment { get; private set; }

    public string Cnpj { get; private set; }

    public string RazaoSocial { get; private set; }

    public string InscricaoEstadual { get; private set; }

    public string Regime { get; private set; }

    public string CertificateA1 { get; private set; }

    public string CertificatePassword { get; private set; }

    public string Csc { get; private set; }

    public string CscId { get; private set; }

    public string ProviderRef { get; private set; }

    public string DocTypeDefault { get; private set; }

    public bool PdvFiscalDefault { get; private set; }

    public string Street { get; private set; }

    public string Number { get; private set; }

    public string Complement { get; private set; }

    public string Neighborhood { get; private set; }

    public string City { get; private set; }

    public string State { get; private set; }

    public string ZipCode { get; private set; }

    public int NfceSeries { get; private set; } = FiscalNumbering.Default.NfceSeries;

    /// <summary>Próximo número da NFC-e; 0 = o provedor numera sozinho.</summary>
    public int NfceNextNumber { get; private set; }

    public int NfeSeries { get; private set; } = FiscalNumbering.Default.NfeSeries;

    /// <summary>Próximo número da NF-e; 0 = o provedor numera sozinho.</summary>
    public int NfeNextNumber { get; private set; }

    public FiscalNumbering Numbering => new(NfceSeries, NfceNextNumber, NfeSeries, NfeNextNumber);

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool HasCertificate => CertificateA1.Length > 0;

    public bool HasCertificatePassword => CertificatePassword.Length > 0;

    public bool HasCsc => Csc.Length > 0;

    /// <summary>Pronto para transmitir: habilitado e fora do rascunho.</summary>
    public bool IsOperational => Enabled && !DraftMode;

    public static FiscalProfile CreateEmpty(TenantId tenantId, DateTimeOffset now) => new(tenantId, now);

    public Result Apply(FiscalProfileInput input, FiscalSecrets secrets, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(secrets);
        if (input.Environment == FiscalEnvironments.Producao && input.DraftMode)
        {
            return FiscalErrors.DraftInProduction;
        }

        Enabled = input.Enabled;
        DraftMode = input.DraftMode;
        Environment = input.Environment;
        Cnpj = input.Cnpj;
        RazaoSocial = input.RazaoSocial;
        InscricaoEstadual = input.InscricaoEstadual;
        Regime = input.Regime;
        CscId = input.CscId;
        ProviderRef = input.ProviderRef ?? ProviderRef;
        DocTypeDefault = input.DocTypeDefault;
        PdvFiscalDefault = input.PdvFiscalDefault;
        Street = input.Street;
        Number = input.Number;
        Complement = input.Complement ?? Complement;
        Neighborhood = input.Neighborhood;
        City = input.City;
        State = input.State;
        ZipCode = input.ZipCode;
        CertificateA1 = secrets.CertificateA1 ?? CertificateA1;
        CertificatePassword = secrets.CertificatePassword ?? CertificatePassword;
        Csc = secrets.Csc ?? Csc;
        UpdatedAt = now;
        return Result.Success();
    }

    public void SetNumbering(FiscalNumbering numbering)
    {
        ArgumentNullException.ThrowIfNull(numbering);
        (NfceSeries, NfceNextNumber, NfeSeries, NfeNextNumber) = (numbering.NfceSeries, numbering.NfceNextNumber, numbering.NfeSeries, numbering.NfeNextNumber);
    }

    public void Disable(DateTimeOffset now)
    {
        Enabled = false;
        UpdatedAt = now;
    }

    /// <summary>
    /// O que falta para emitir (rótulos em pt-BR, no formato do Nest). Vazio = pronto. <paramref name="incompleteProducts"/>:
    /// produtos ATIVOS sem tributação completa (ver <c>ProductFiscal.IsComplete</c>); a nota sairia sem NCM/CFOP.
    /// </summary>
    public IReadOnlyList<string> Readiness(int incompleteProducts = 0)
    {
        var checks = new (string Label, string Value)[]
        {
            ("CNPJ", Cnpj), ("razão social", RazaoSocial), ("inscrição estadual", InscricaoEstadual), ("regime tributário", Regime),
            ("logradouro", Street), ("número", Number), ("bairro", Neighborhood), ("cidade", City), ("UF", State), ("CEP", ZipCode),
            ("certificado A1", CertificateA1), ("senha do certificado", CertificatePassword), ("CSC", Csc), ("ID do CSC", CscId),
        };
        IReadOnlyList<string> missing = [.. checks.Where(c => string.IsNullOrWhiteSpace(c.Value)).Select(c => $"{c.Label} ausente")];
        return incompleteProducts > 0 ? [.. missing, $"{incompleteProducts} produto(s) ativo(s) sem tributação completa"] : missing;
    }

    /// <summary>Resposta de quem nunca configurou nada.</summary>
    public static readonly IReadOnlyList<string> NotConfigured = ["CNPJ ausente", "certificado A1 ausente", "endereço fiscal ausente"];
}

/// <summary>
/// Situação fiscal de UM pedido (documento no provedor). Fica à parte do pedido, que não carrega dado fiscal. A emissão em
/// si (envio ao provedor) é feita por quem consome a fila; aqui mora o estado e as regras de repetir e cancelar.
/// </summary>
public sealed class FiscalDocument : AggregateRoot<Guid>, ITenantOwned
{
    /// <summary>Teto nacional da NFC-e (Ajuste SINIEF 19/16, cláusula décima quinta). Depois disso é com o contador.</summary>
    public static readonly TimeSpan NfceCancelWindow = TimeSpan.FromMinutes(30);

    /// <summary>Teto nacional da NF-e (Ajuste SINIEF 07/05, cláusula décima segunda). Onde o estado dá menos, quem recusa é a SEFAZ.</summary>
    public static readonly TimeSpan NfeCancelWindow = TimeSpan.FromHours(24);

    private FiscalDocument()
        : base(Guid.Empty)
    {
        DocType = FiscalDocTypes.Nfce;
        Status = FiscalStatuses.NaoFiscal;
        BuyerCnpj = LastError = ProviderId = Chave = Numero = Serie = Protocolo = DanfeUrl = XmlUrl = string.Empty;
    }

    private FiscalDocument(TenantId tenantId, Guid orderId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        DocType = FiscalDocTypes.Nfce;
        Status = FiscalStatuses.NaoFiscal;
        BuyerCnpj = LastError = ProviderId = Chave = Numero = Serie = Protocolo = DanfeUrl = XmlUrl = string.Empty;
        TenantId = tenantId;
        OrderId = orderId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public string DocType { get; private set; }

    public string BuyerCnpj { get; private set; }

    public string Status { get; private set; }

    public DateTimeOffset? RequestedAt { get; private set; }

    public string LastError { get; private set; }

    /// <summary>Quantas vezes o provedor recusou este documento. Entra na chave de idempotência: ver <see cref="EmissionKey"/>.</summary>
    public int Rejections { get; private set; }

    /// <summary>
    /// Chave de idempotência da emissão. Igual em toda repetição por falha ou demora (a nota pode ter saído e a resposta se perdido),
    /// nova só depois de uma recusa: com a mesma chave o provedor devolveria a recusa antiga mesmo com o cadastro corrigido.
    /// </summary>
    public string EmissionKey => Rejections == 0 ? $"order:{OrderId}" : $"order:{OrderId}:{Rejections}";

    public string ProviderId { get; private set; }

    public string Chave { get; private set; }

    public string Numero { get; private set; }

    public string Serie { get; private set; }

    public string Protocolo { get; private set; }

    public string DanfeUrl { get; private set; }

    public string XmlUrl { get; private set; }

    public DateTimeOffset? AuthorizedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static FiscalDocument CreateFor(TenantId tenantId, Guid orderId, DateTimeOffset now) => new(tenantId, orderId, now);

    /// <summary>O retry do painel parte de "rejeitada". Nota autorizada fica como está; cancelada abre outra nota, com outra chave.</summary>
    public void MarkRejected(DateTimeOffset now)
    {
        if (Status == FiscalStatuses.Autorizada)
        {
            return;
        }

        if (Status == FiscalStatuses.Cancelada)
        {
            Rejections++;
            ProviderId = string.Empty;
        }

        Status = FiscalStatuses.Rejeitada;
        UpdatedAt = now;
    }

    /// <summary>Pede a emissão. Documento já autorizado ou em andamento não é repetido (devolve false).</summary>
    public bool Request(string docType, string buyerCnpj, DateTimeOffset now)
    {
        if (Status is FiscalStatuses.Autorizada or FiscalStatuses.Pendente)
        {
            return false;
        }

        DocType = docType;
        BuyerCnpj = buyerCnpj;
        Status = FiscalStatuses.Pendente;
        RequestedAt = now;
        LastError = string.Empty;
        UpdatedAt = now;
        Raise(new FiscalEmitRequested(Id, OrderId, TenantId, docType, now));
        return true;
    }

    public const int MaxError = 500;

    /// <summary>Ainda falta emitir: pendente (na fila ou aguardando o provedor) ou rejeitada (a fila tenta de novo).</summary>
    public bool NeedsEmission => Status is FiscalStatuses.Pendente or FiscalStatuses.Rejeitada;

    /// <summary>A emissão falhou ou o provedor recusou: guarda o motivo (a tela mostra) e marca rejeitada.</summary>
    public void Reject(string error, DateTimeOffset now)
    {
        Status = FiscalStatuses.Rejeitada;
        LastError = error.Length > MaxError ? error[..MaxError] : error;
        UpdatedAt = now;
    }

    /// <summary>O provedor respondeu que a nota foi recusada: a próxima emissão é outra tentativa, com outra chave.</summary>
    public void RejectByProvider(string error, DateTimeOffset now)
    {
        Rejections++;
        ProviderId = string.Empty; // a nota pendente acabou: a próxima é outra
        RejectForGood(error, now);
    }

    /// <summary>Recusa que não se repete sozinha: fica parada até alguém corrigir, então a loja é avisada.</summary>
    public void RejectForGood(string error, DateTimeOffset now)
    {
        Reject(error, now);
        Raise(new FiscalNoteRejected(OrderId, TenantId, LastError, now));
    }

    /// <summary>O provedor aceitou e ainda processa: fica pendente com o id dele, e a fila volta a perguntar.</summary>
    public void AwaitProvider(string providerId, DateTimeOffset now)
    {
        Status = FiscalStatuses.Pendente;
        ProviderId = providerId;
        LastError = "Aguardando autorização do provedor.";
        UpdatedAt = now;
    }

    /// <summary>Autorização devolvida pelo provedor (usada por quem consome a fila de emissão).</summary>
    public void Authorize(string providerId, string chave, string numero, string serie, string protocolo, string danfeUrl, string xmlUrl, DateTimeOffset now)
    {
        Status = FiscalStatuses.Autorizada;
        ProviderId = providerId;
        Chave = chave;
        Numero = numero;
        Serie = serie;
        Protocolo = protocolo;
        DanfeUrl = danfeUrl;
        XmlUrl = xmlUrl;
        LastError = string.Empty;
        AuthorizedAt = now;
        UpdatedAt = now;
        Raise(new FiscalNoteAuthorized(OrderId, TenantId, providerId, chave, now, now));
    }

    /// <summary>Só documento autorizado, com id no provedor e dentro da janela do tipo da nota.</summary>
    public Result CanCancel(DateTimeOffset now)
    {
        if (Status != FiscalStatuses.Autorizada || ProviderId.Length == 0)
        {
            return FiscalErrors.NoAuthorizedDocument;
        }

        var (window, label) = DocType == FiscalDocTypes.Nfe ? (NfeCancelWindow, "24 horas") : (NfceCancelWindow, "30 minutos");
        return AuthorizedAt is { } at && now - at > window ? FiscalErrors.CancelWindowExpired(label) : Result.Success();
    }

    public void MarkCancelled(DateTimeOffset now)
    {
        Status = FiscalStatuses.Cancelada;
        LastError = string.Empty;
        UpdatedAt = now;
        Raise(new FiscalNoteCancelled(OrderId, TenantId, ProviderId, Chave, now));
    }
}

/// <summary>A emissão foi pedida (pedido pago, perfil operacional): quem consome a fila chama o provedor.</summary>
public sealed record FiscalEmitRequested(Guid DocumentId, Guid OrderId, TenantId TenantId, string DocType, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>A nota foi autorizada: quem consome a fila busca o XML e guarda a nossa cópia.</summary>
public sealed record FiscalNoteAuthorized(Guid OrderId, TenantId TenantId, string ProviderId, string Chave, DateTimeOffset AuthorizedAt, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>A nota foi recusada e só volta a ser emitida se alguém corrigir e pedir de novo.</summary>
public sealed record FiscalNoteRejected(Guid OrderId, TenantId TenantId, string Reason, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>A nota foi cancelada: quem consome a fila busca o XML do evento de cancelamento e o guarda junto do da nota.</summary>
public sealed record FiscalNoteCancelled(Guid OrderId, TenantId TenantId, string ProviderId, string Chave, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>
/// XML autorizado de uma nota (procNFe), guardado por nós. Separado do <see cref="FiscalDocument"/> porque é arquivo morto: uma nota
/// cancelada e emitida de novo tem dois XMLs, e os dois precisam continuar existindo.
/// </summary>
public sealed class FiscalXml : AggregateRoot<Guid>, ITenantOwned
{
    private FiscalXml()
        : base(Guid.Empty) => Chave = Xml = string.Empty;

    private FiscalXml(TenantId tenantId, Guid orderId, string chave, string xml, DateTimeOffset authorizedAt, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        OrderId = orderId;
        Chave = chave;
        Xml = xml;
        AuthorizedAt = authorizedAt;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public string Chave { get; private set; }

    public string Xml { get; private set; }

    /// <summary>XML do evento de cancelamento (procEventoNFe); null = nota não cancelada ou evento ainda não recebido.</summary>
    public string? CancellationXml { get; private set; }

    public DateTimeOffset AuthorizedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static FiscalXml Create(TenantId tenantId, Guid orderId, string chave, string xml, DateTimeOffset authorizedAt, DateTimeOffset now) =>
        new(tenantId, orderId, chave, xml, authorizedAt, now);

    public void AttachCancellation(string xml) => CancellationXml = xml;
}
