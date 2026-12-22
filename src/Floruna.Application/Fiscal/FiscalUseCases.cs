using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Fiscal;

/// <summary>Perfil sem os segredos: a tela só sabe se existem (<c>has*</c>).</summary>
public sealed record FiscalProfileView(
    string Id, bool Enabled, bool DraftMode, string Environment, string Cnpj, string RazaoSocial, string InscricaoEstadual, string Regime, string CscId, string ProviderRef,
    string DocTypeDefault, bool PdvFiscalDefault, string Street, string Number, string Complement, string Neighborhood, string City, string State, string ZipCode,
    string CreatedAt, string UpdatedAt, bool HasCertificate, bool HasCertificatePassword, bool HasCsc, int NfceSeries, int NfceNextNumber, int NfeSeries, int NfeNextNumber)
{
    public static FiscalProfileView From(FiscalProfile p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.Enabled, p.DraftMode, p.Environment, p.Cnpj, p.RazaoSocial, p.InscricaoEstadual, p.Regime, p.CscId, p.ProviderRef, p.DocTypeDefault,
            p.PdvFiscalDefault, p.Street, p.Number, p.Complement, p.Neighborhood, p.City, p.State, p.ZipCode, CatalogMapping.Iso(p.CreatedAt), CatalogMapping.Iso(p.UpdatedAt),
            p.HasCertificate, p.HasCertificatePassword, p.HasCsc, p.NfceSeries, p.NfceNextNumber, p.NfeSeries, p.NfeNextNumber);
    }
}

public sealed record FiscalProfileResponse(FiscalProfileView? Profile, bool Allowed, IReadOnlyList<string> Readiness);

public sealed record QueuedResponse(bool Queued);

public sealed record CancelledResponse(bool Cancelled);

public interface IFiscalRepository
{
    /// <summary>Perfil da loja, rastreado (null se nunca configurou).</summary>
    Task<FiscalProfile?> GetProfileAsync(CancellationToken cancellationToken);

    void Add(FiscalProfile profile);

    Task<FiscalDocument?> GetDocumentAsync(Guid orderId, CancellationToken cancellationToken);

    void Add(FiscalDocument document);

    void Add(FiscalXml xml);

    /// <summary>XML guardado de uma nota, para alterar.</summary>
    Task<FiscalXml?> XmlOfAsync(string chave, CancellationToken cancellationToken);

    Task<bool> HasXmlAsync(string chave, CancellationToken cancellationToken);

    /// <summary>XML da nota mais recente do pedido.</summary>
    Task<FiscalXml?> LatestXmlAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Notas autorizadas no período, inclusive as canceladas depois e as que ainda não têm XML.</summary>
    Task<IReadOnlyList<FiscalArchiveRow>> ArchiveAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    /// <summary>Produtos ATIVOS da loja sem tributação completa (entram na prontidão, como no Nest).</summary>
    Task<int> CountIncompleteActiveProductsAsync(CancellationToken cancellationToken);

    /// <summary>Tributação dos produtos do pedido; produto apagado não aparece no dicionário.</summary>
    Task<IReadOnlyDictionary<Guid, Domain.Catalog.ProductFiscal>> ProductFiscalAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken);
}

/// <summary>Provedor fiscal da PLATAFORMA (um adaptador neutro; o endpoint configurado traduz para Focus, PlugNotas etc.).</summary>
public interface IFiscalProvider
{
    /// <summary>
    /// Emite nota de venda pela internet (NF-e com <c>indPres</c> 2). False = pedido online pago não pede nota sozinho: a recusa certa
    /// só apareceria para o cliente como "nota rejeitada".
    /// </summary>
    bool EmitsOnlineOrders { get; }

    Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken);

    /// <summary>XML autorizado (procNFe) de uma nota já emitida.</summary>
    Task<Result<string>> GetXmlAsync(string providerId, CancellationToken cancellationToken);

    /// <summary>XML do evento de cancelamento de uma nota já cancelada.</summary>
    Task<Result<string>> GetCancellationXmlAsync(string providerId, CancellationToken cancellationToken);

    /// <summary>PDF do documento auxiliar (DANFE), pronto para imprimir.</summary>
    Task<Result<byte[]>> GetDanfeAsync(string providerId, CancellationToken cancellationToken);

    /// <summary>Pede a emissão. Falha do provedor (fora do ar, não configurado, HTTP de erro) volta como <c>Error</c>; recusa de negócio vem em <see cref="FiscalEmitResult"/>.</summary>
    Task<Result<FiscalEmitResult>> EmitAsync(FiscalEmitRequest request, CancellationToken cancellationToken);
}

public sealed record FiscalAddress(string Street, string Number, string Complement, string Neighborhood, string City, string State, string ZipCode);

/// <summary>Emitente com os segredos já decifrados (só existem em memória, na hora da chamada).</summary>
public sealed record FiscalIssuer(
    string Cnpj, string RazaoSocial, string InscricaoEstadual, string Regime, FiscalAddress Address, string CertificateA1, string CertificatePassword, string Csc, string CscId)
{
    /// <summary>De onde a numeração de produção continua.</summary>
    public FiscalNumbering Numbering { get; init; } = FiscalNumbering.Default;
}

/// <summary>Item do documento, com a tributação do produto (mesmos campos do Nest).</summary>
public sealed record FiscalLine(
    string Code, string Description, int Quantity, long UnitPrice, string Ncm, string Cest, string Origem, string Cfop, string Csosn, string Cst, string Unidade);

/// <summary>Quem comprou, para a NF-e. <c>Address</c> é o da entrega; null = retirada na loja (o checkout não pede endereço).</summary>
public sealed record FiscalBuyer(string Document, string Name, FiscalAddress? Address);

/// <summary>Uma forma de pagamento da venda (centavos), nos nomes do contrato: <c>dinheiro, pix, cartao_debito, cartao_credito, outro</c>.</summary>
public sealed record FiscalPayment(string Method, long Amount);

/// <summary>
/// Valores da venda em centavos: <c>Total = Subtotal - Discount + DeliveryFee + GiftCardFee - Cashback</c>. A nota exige as formas de
/// pagamento e o frete; sem eles os itens não fecham com o total. <c>Cashback</c> é forma de pagamento, não desconto, e por isso a
/// soma de <c>Payments</c> é o <c>Total</c> (o que foi pago fora do cashback).
/// </summary>
public sealed record FiscalOrderPayload(string Id, long Subtotal, long Discount, long Total, string BuyerCnpj, IReadOnlyList<FiscalLine> Items)
{
    /// <summary><c>online</c> ou <c>pdv</c>: decide a indicação de presença do comprador.</summary>
    public string Origin { get; init; } = "online";

    /// <summary>Só no pedido online.</summary>
    public FiscalBuyer? Buyer { get; init; }

    /// <summary>Pix gerado pelo gateway (dinâmico); false = chave Pix da loja (estático) ou balcão.</summary>
    public bool PaidViaGateway { get; init; }

    public long DeliveryFee { get; init; }

    public long GiftCardFee { get; init; }

    public long Cashback { get; init; }

    public IReadOnlyList<FiscalPayment> Payments { get; init; } = [];
}

public sealed record FiscalEmitRequest(string IdempotencyKey, string Environment, string DocType, FiscalIssuer Issuer, FiscalOrderPayload Order)
{
    /// <summary>Id da nota que o provedor já recebeu e ainda não resolveu; vazio = primeira emissão. Não se emite outra: pergunta-se por esta.</summary>
    public string PendingProviderId { get; init; } = string.Empty;
}

/// <summary><c>Status</c>: <c>authorized</c>, <c>rejected</c> ou <c>processing</c> (qualquer outro valor é tratado como recusa).</summary>
public sealed record FiscalEmitResult(string Id, string Status, string Chave, string Numero, string Serie, string Protocolo, string DanfeUrl, string XmlUrl, string Message);

public static class FiscalSecretContexts
{
    /// <summary>Um contexto por campo: o certificado copiado para o campo da senha não decifra.</summary>
    public static string Field(TenantId tenantId, string field) => $"fiscal:{tenantId}:{field}";
}

public sealed record GetFiscalProfileQuery : IQuery<FiscalProfileResponse>;

public sealed record SaveFiscalProfileCommand(
    bool? Enabled, bool? DraftMode, string? Environment, string? Cnpj, string? RazaoSocial, string? InscricaoEstadual, string? Regime, string? CertificateA1,
    string? CertificatePassword, string? Csc, string? CscId, string? ProviderRef, string? DocTypeDefault, bool? PdvFiscalDefault, string? Street, string? Number,
    string? Complement, string? Neighborhood, string? City, string? State, string? ZipCode, int? NfceSeries, int? NfceNextNumber, int? NfeSeries, int? NfeNextNumber) : ICommand<FiscalProfileResponse>;

public sealed record RetryFiscalCommand(string OrderId) : ICommand<QueuedResponse>;

public sealed record CancelFiscalCommand(string OrderId, string? Reason) : ICommand<CancelledResponse>;

internal sealed partial class SaveFiscalProfileValidator : AbstractValidator<SaveFiscalProfileCommand>
{
    private const string SeriesMessage = "A série da nota deve ficar entre 0 e 889.";
    private const string NumberMessage = "O próximo número da nota deve ter até 9 dígitos.";

    public SaveFiscalProfileValidator()
    {
        RuleFor(x => x.Enabled).NotNull();
        RuleFor(x => x.DraftMode).NotNull();
        RuleFor(x => x.PdvFiscalDefault).NotNull();
        RuleFor(x => x.Environment).Must(v => v is not null && FiscalEnvironments.All.Contains(v)).WithMessage("environment deve ser um de: " + string.Join(", ", FiscalEnvironments.All));
        RuleFor(x => x.Cnpj).NotNull().Matches(Digits14()).WithMessage("cnpj deve ter 14 dígitos.");
        RuleFor(x => x.RazaoSocial).NotNull().MaximumLength(160);
        RuleFor(x => x.InscricaoEstadual).NotNull().MaximumLength(30);
        RuleFor(x => x.Regime).Must(v => v is not null && TaxRegimes.All.Contains(v)).WithMessage("regime deve ser um de: " + string.Join(", ", TaxRegimes.All));
        RuleFor(x => x.CscId).NotNull();
        RuleFor(x => x.DocTypeDefault).Must(v => v is not null && FiscalDocTypes.All.Contains(v)).WithMessage("docTypeDefault deve ser um de: " + string.Join(", ", FiscalDocTypes.All));
        RuleFor(x => x.Street).NotNull();
        RuleFor(x => x.Number).NotNull();
        RuleFor(x => x.Neighborhood).NotNull();
        RuleFor(x => x.City).NotNull();
        RuleFor(x => x.State).NotNull().Matches(TwoLetters()).WithMessage("state deve ser a UF com duas letras maiúsculas.");
        RuleFor(x => x.ZipCode).NotNull().Matches(Digits8()).WithMessage("zipCode deve ter 8 dígitos.");
        RuleFor(x => x.NfceSeries).InclusiveBetween(0, FiscalNumbering.MaxSeries).WithMessage(SeriesMessage);
        RuleFor(x => x.NfeSeries).InclusiveBetween(0, FiscalNumbering.MaxSeries).WithMessage(SeriesMessage);
        RuleFor(x => x.NfceNextNumber).InclusiveBetween(0, FiscalNumbering.MaxNumber).WithMessage(NumberMessage);
        RuleFor(x => x.NfeNextNumber).InclusiveBetween(0, FiscalNumbering.MaxNumber).WithMessage(NumberMessage);
    }

    [GeneratedRegex(@"^\d{14}$")]
    private static partial Regex Digits14();

    [GeneratedRegex(@"^[A-Z]{2}$")]
    private static partial Regex TwoLetters();

    [GeneratedRegex(@"^\d{8}$")]
    private static partial Regex Digits8();
}

internal sealed class FiscalHandlers(
    IFiscalRepository repository, IOrderRepository orders, IFiscalProvider provider, ISecretProtector secrets, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetFiscalProfileQuery, FiscalProfileResponse>,
      ICommandHandler<SaveFiscalProfileCommand, FiscalProfileResponse>,
      ICommandHandler<RetryFiscalCommand, QueuedResponse>,
      ICommandHandler<CancelFiscalCommand, CancelledResponse>
{
    private bool Allowed => PlanCatalog.For(tenantContext.Tenant?.EffectivePlan ?? TenantPlan.Free).Allows(PlanFeature.Fiscal);

    public async Task<Result<FiscalProfileResponse>> Handle(GetFiscalProfileQuery request, CancellationToken cancellationToken)
    {
        var profile = await repository.GetProfileAsync(cancellationToken);
        return profile is null
            ? new FiscalProfileResponse(null, Allowed, FiscalProfile.NotConfigured)
            : new FiscalProfileResponse(FiscalProfileView.From(profile), Allowed, profile.Readiness(await repository.CountIncompleteActiveProductsAsync(cancellationToken)));
    }

    public async Task<Result<FiscalProfileResponse>> Handle(SaveFiscalProfileCommand request, CancellationToken cancellationToken)
    {
        if (!Allowed)
        {
            return FiscalErrors.PlanRequired;
        }

        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        var existing = await repository.GetProfileAsync(cancellationToken);
        var profile = existing ?? FiscalProfile.CreateEmpty(tenantId, now);

        // Segredo vazio/ausente mantém o que está guardado; preenchido é cifrado por campo.
        string? Seal(string field, string? incoming) =>
            string.IsNullOrWhiteSpace(incoming) ? null : secrets.Protect(incoming.Trim(), FiscalSecretContexts.Field(tenantId, field));

        var applied = profile.Apply(
            new FiscalProfileInput(
                request.Enabled!.Value, request.DraftMode!.Value, request.Environment!, request.Cnpj!, request.RazaoSocial!, request.InscricaoEstadual!, request.Regime!, request.CscId!,
                request.ProviderRef, request.DocTypeDefault!, request.PdvFiscalDefault!.Value, request.Street!, request.Number!, request.Complement, request.Neighborhood!,
                request.City!, request.State!, request.ZipCode!),
            new FiscalSecrets(Seal("certificateA1", request.CertificateA1), Seal("certificatePassword", request.CertificatePassword), Seal("csc", request.Csc)),
            now);
        if (applied.IsFailure)
        {
            return applied.Error;
        }

        // Ausente mantém o que está guardado: painel antigo não conhece estes campos.
        profile.SetNumbering(new FiscalNumbering(
            request.NfceSeries ?? profile.NfceSeries, request.NfceNextNumber ?? profile.NfceNextNumber,
            request.NfeSeries ?? profile.NfeSeries, request.NfeNextNumber ?? profile.NfeNextNumber));

        var readiness = profile.Readiness(await repository.CountIncompleteActiveProductsAsync(cancellationToken));
        var incomplete = profile.Enabled && readiness.Count > 0;
        if (incomplete)
        {
            // Habilitar com cadastro incompleto: grava desabilitado e recusa.
            profile.Disable(now);
        }

        if (existing is null)
        {
            repository.Add(profile);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return incomplete ? FiscalErrors.Incomplete(readiness) : new FiscalProfileResponse(FiscalProfileView.From(profile), true, readiness);
    }

    public async Task<Result<QueuedResponse>> Handle(RetryFiscalCommand request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.OrderId, out var orderId) || await orders.GetAsync(new OrderId(orderId), cancellationToken) is not { } order)
        {
            return FiscalErrors.OrderNotFound;
        }

        if (order.PaymentStatus != "approved")
        {
            return FiscalErrors.OrderNotPaid;
        }

        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        var document = await repository.GetDocumentAsync(orderId, cancellationToken);
        if (document is null)
        {
            document = FiscalDocument.CreateFor(tenantId, orderId, now);
            repository.Add(document);
        }

        // Repetir parte de "rejeitada" (como no Nest); a marcação fica mesmo se a loja não estiver pronta para emitir.
        document.MarkRejected(now);
        var docType = order.Origin == "online" ? FiscalDocTypes.Nfe : document.DocType;
        var profile = await repository.GetProfileAsync(cancellationToken);
        var queued = Allowed && profile is { IsOperational: true } && document.Request(docType, document.BuyerCnpj, now);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new QueuedResponse(queued);
    }

    public async Task<Result<CancelledResponse>> Handle(CancelFiscalCommand request, CancellationToken cancellationToken)
    {
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length < 15)
        {
            return FiscalErrors.ReasonTooShort;
        }

        var document = Guid.TryParse(request.OrderId, out var orderId) ? await repository.GetDocumentAsync(orderId, cancellationToken) : null;
        var now = clock.GetUtcNow();
        var can = document?.CanCancel(now) ?? Result.Failure(FiscalErrors.NoAuthorizedDocument);
        if (can.IsFailure)
        {
            return can.Error;
        }

        // A norma só deixa cancelar a NF-e enquanto a mercadoria não circulou; no balcão a janela curta já resolve.
        if (document!.DocType == FiscalDocTypes.Nfe && (await orders.GetAsync(new OrderId(orderId), cancellationToken))?.Status is OrderStatus.EmEntrega or OrderStatus.Entregue)
        {
            return FiscalErrors.GoodsAlreadyLeft;
        }

        var cancelled = await provider.CancelAsync(document.ProviderId, reason, cancellationToken);
        if (cancelled.IsFailure)
        {
            return cancelled.Error;
        }

        document.MarkCancelled(clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new CancelledResponse(true);
    }
}
