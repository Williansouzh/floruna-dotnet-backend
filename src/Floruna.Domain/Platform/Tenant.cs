using System.Security.Cryptography;
using Floruna.SharedKernel;

namespace Floruna.Domain.Platform;

public enum TenantStatus
{
    Active = 0,
    Suspended = 1,
}

/// <summary>
/// A loja (tenant). Raiz de agregado do contexto Platform.
/// </summary>
/// <remarks>
/// <para>Repare no que NÃO existe aqui: setters públicos. O estado só muda
/// por métodos com nome de negócio (<see cref="Suspend"/>,
/// <see cref="StartTrial"/>), que protegem as invariantes. Isso é o
/// oposto do "modelo anêmico" (classe só com get/set e regra espalhada
/// em services).</para>
/// <para>O Tenant NÃO implementa <see cref="ITenantOwned"/>: ele é a própria
/// fronteira, uma entidade global da plataforma.</para>
/// </remarks>
public sealed class Tenant : AggregateRoot<TenantId>
{
    public const int TrialDays = 14;
    public const int DunningGraceDays = 7;

    // Construtor para o EF Core (materialização). Não usar no código.
    private Tenant()
        : base(default)
    {
        Name = string.Empty;
        Slug = null!;
        ReferralCode = string.Empty;
        Currency = Money.DefaultCurrency;
        TimeZone = string.Empty;
        Locale = string.Empty;
        Profile = StoreProfile.Empty;
        SupportedLocales = [];
    }

    private Tenant(TenantId id, string name, TenantSlug slug, DateTimeOffset now)
        : base(id)
    {
        Name = name;
        Slug = slug;
        Status = TenantStatus.Active;
        Plan = TenantPlan.Free;
        ReferralCode = $"FLORA-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
        Currency = Money.DefaultCurrency;
        TimeZone = "America/Sao_Paulo";
        Locale = "pt-BR";
        Profile = StoreProfile.Empty;
        SupportedLocales = [StoreLocales.Default];
        CreatedAt = now;
    }

    public string Name { get; private set; }

    public TenantSlug Slug { get; private set; }

    public TenantStatus Status { get; private set; }

    /// <summary>O que foi PAGO. Para o que vale agora, use <see cref="EffectivePlan"/>.</summary>
    public TenantPlan Plan { get; private set; }

    public DateTimeOffset? TrialEndsAt { get; private set; }

    /// <summary>
    /// Plano que o teste grátis libera. O cadastro comum ganha o Pro (padrão); a plataforma pode conceder outro
    /// como cortesia (ex.: Completo para cliente parceira) sem marcar a loja como assinante. Nunca é Free.
    /// </summary>
    public TenantPlan TrialPlan { get; private set; } = TenantPlan.Pro;

    public DateTimeOffset? PastDueSince { get; private set; }

    /// <summary>Domínio próprio. Só roteia tráfego depois de verificado (prova de posse via DNS).</summary>
    public string? CustomDomain { get; private set; }

    public bool CustomDomainVerified { get; private set; }

    /// <summary>Valor que o lojista publica no TXT <c>_flora-verify.{dominio}</c> para provar posse.</summary>
    public string? CustomDomainToken { get; private set; }

    public DateTimeOffset? CustomDomainVerifiedAt { get; private set; }

    public string ReferralCode { get; private set; }

    public string Currency { get; private set; }

    public string TimeZone { get; private set; }

    public string Locale { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Concluiu o assistente de primeiro acesso (nome, cores e capa).</summary>
    public bool OnboardingCompleted { get; private set; }

    /// <summary>
    /// Quando a loja foi PUBLICADA. <c>null</c> = rascunho: existe no painel, mas a vitrine pública fica
    /// "em preparação". Cadastros novos nascem em rascunho.
    /// </summary>
    public DateTimeOffset? GoLiveAt { get; private set; }

    /// <summary>Respostas da descoberta do onboarding (personalidade, ocasiões, meta, região).</summary>
    public StoreProfile Profile { get; private set; }

    /// <summary>Idiomas da vitrine. INVARIANTE: o idioma padrão (<see cref="Locale"/>) pertence à lista.</summary>
    public IReadOnlyList<string> SupportedLocales { get; private set; }

    /// <summary>Quando o plano pago foi ativado.</summary>
    public DateTimeOffset? PlanActivatedAt { get; private set; }

    /// <summary>Plano que o checkout da assinatura vai ativar quando o gateway confirmar.</summary>
    public TenantPlan? PendingPlan { get; private set; }

    /// <summary>Assinatura (preapproval) na conta do gateway da PLATAFORMA. Nula = plano concedido à mão ou grátis.</summary>
    public string? SubscriptionId { get; private set; }

    /// <summary>Avisos de cobrança já enviados no período de graça.</summary>
    public int DunningNoticesSent { get; private set; }

    /// <summary>Loja que indicou esta (código de indicação usado no cadastro).</summary>
    public TenantId? ReferredByTenantId { get; private set; }

    /// <summary>Factory method: única forma de criar uma loja válida.</summary>
    public static Result<Tenant> Create(string? name, string? slug, DateTimeOffset now)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        if (trimmedName.Length is < 2 or > 80)
        {
            return TenantErrors.NameInvalid;
        }

        var slugResult = TenantSlug.Create(slug);
        if (slugResult.IsFailure)
        {
            return slugResult.Error;
        }

        var tenant = new Tenant(TenantId.New(), trimmedName, slugResult.Value, now);
        tenant.Raise(new TenantCreated(tenant.Id, tenant.Slug.Value, now));
        return tenant;
    }

    /// <summary>Teste grátis do plano Pro. Não altera <see cref="Plan"/> (que reflete só o que foi pago).</summary>
    public void StartTrial(DateTimeOffset now) => TrialEndsAt = now.AddDays(TrialDays);

    public bool InTrial(DateTimeOffset now) => Plan == TenantPlan.Free && TrialEndsAt > now;

    /// <summary>
    /// Plano que vale AGORA (equivale ao virtual <c>effectivePlan</c> do Nest):
    /// pago continua valendo na carência de inadimplência; depois, cai para free.
    /// Teste grátis vigente vale como o <see cref="TrialPlan"/> (Pro, salvo cortesia).
    /// </summary>
    public TenantPlan EffectivePlan(DateTimeOffset now)
    {
        if (Plan != TenantPlan.Free)
        {
            return PastDueSince is null || now <= PastDueSince.Value.AddDays(DunningGraceDays)
                ? Plan
                : TenantPlan.Free;
        }

        return InTrial(now) ? TrialPlan : TenantPlan.Free;
    }

    /// <summary>Vitrine pública visível: loja ativa E publicada (equivale ao virtual <c>isLive</c> do Nest).</summary>
    public bool IsLive(DateTimeOffset now) => Status == TenantStatus.Active && GoLiveAt is { } at && at <= now;

    public Result Rename(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is < 2 or > 80)
        {
            return TenantErrors.NameInvalid;
        }

        Name = trimmed;
        return Result.Success();
    }

    public void SetOnboardingCompleted(bool completed) => OnboardingCompleted = completed;

    /// <summary>Indicação no cadastro: a loja que indicou (nunca ela mesma).</summary>
    public void ReferredBy(TenantId referrer)
    {
        if (referrer != Id)
        {
            ReferredByTenantId = referrer;
        }
    }

    public void UpdateProfile(StoreProfile profile) => Profile = profile ?? throw new ArgumentNullException(nameof(profile));

    /// <summary>Idiomas da vitrine; o padrão entra na lista mesmo que o lojista o tenha desmarcado.</summary>
    public void SetSupportedLocales(IEnumerable<string> requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        var unique = requested.Distinct(StringComparer.Ordinal).ToList();
        SupportedLocales = unique.Contains(Locale, StringComparer.Ordinal) ? unique : [Locale, .. unique];
    }

    /// <summary>Publica a vitrine. Idempotente: publicar de novo mantém a data original.</summary>
    public void Publish(DateTimeOffset now) => GoLiveAt ??= now;

    public void Unpublish() => GoLiveAt = null;

    /// <summary>
    /// Plano pago (ou concedido à mão): troca de plano encerra qualquer inadimplência anterior
    /// (virar pago é regularização; virar grátis é o desfecho dela).
    /// </summary>
    public void SetPlan(TenantPlan plan, string? subscriptionId, DateTimeOffset now)
    {
        Plan = plan;
        SubscriptionId = subscriptionId;
        PlanActivatedAt = plan == TenantPlan.Free ? null : now;
        PendingPlan = null;
        PastDueSince = null;
        DunningNoticesSent = 0;
    }

    /// <summary>Assinatura criada no gateway, aguardando a autorização do pagamento.</summary>
    public void AwaitSubscription(string subscriptionId, TenantPlan pending)
    {
        SubscriptionId = subscriptionId;
        PendingPlan = pending;
    }

    public void ClearPastDue()
    {
        PastDueSince = null;
        DunningNoticesSent = 0;
    }

    /// <summary>Domínio próprio concedido pelo suporte: vale sem prova de DNS (o superadmin responde por ele).</summary>
    public void GrantCustomDomain(CustomDomainName domain, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(domain);
        CustomDomain = domain.Value;
        CustomDomainToken = null;
        CustomDomainVerified = true;
        CustomDomainVerifiedAt = now;
    }

    /// <summary>Downgrade: o domínio deixa de rotear até ser verificado de novo.</summary>
    public void SuspendCustomDomainRouting()
    {
        CustomDomainVerified = false;
        CustomDomainVerifiedAt = null;
    }

    public void Suspend()
    {
        if (Status == TenantStatus.Suspended)
        {
            return; // idempotente
        }

        Status = TenantStatus.Suspended;
    }

    public void Reactivate() => Status = TenantStatus.Active;

    public void MarkPastDue(DateTimeOffset since) => PastDueSince ??= since;

    /// <summary>
    /// Reivindica um domínio. Ainda NÃO roteia: só depois de provar posse via DNS
    /// (senão qualquer lojista poderia sequestrar o domínio de outra pessoa).
    /// Token novo a cada pedido: trocar de domínio invalida a prova anterior.
    /// </summary>
    public void RequestCustomDomain(CustomDomainName domain, string verificationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(verificationToken);
        CustomDomain = domain.Value;
        CustomDomainToken = verificationToken;
        CustomDomainVerified = false;
        CustomDomainVerifiedAt = null;
    }

    /// <summary>Conclui a verificação se o TXT publicado contém o token esperado.</summary>
    public Result VerifyCustomDomain(IReadOnlyCollection<string> publishedTxtValues, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(publishedTxtValues);
        if (CustomDomain is null || CustomDomainToken is null)
        {
            return CustomDomainErrors.NothingPending;
        }

        if (!publishedTxtValues.Contains(CustomDomainToken, StringComparer.Ordinal))
        {
            return CustomDomainErrors.TxtMismatch(CustomDomainName.VerificationRecordFor(CustomDomain));
        }

        CustomDomainVerified = true;
        CustomDomainVerifiedAt = now;
        return Result.Success();
    }

    public void RemoveCustomDomain()
    {
        CustomDomain = null;
        CustomDomainToken = null;
        CustomDomainVerified = false;
        CustomDomainVerifiedAt = null;
    }
}

public sealed record TenantCreated(TenantId TenantId, string Slug, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Respostas da descoberta do onboarding. Valores livres no armazenamento; a API valida os enums.</summary>
public sealed record StoreProfile(string? Personality, IReadOnlyList<string> Occasions, string? Goal, string Region)
{
    public static readonly StoreProfile Empty = new(null, [], null, string.Empty);
}

/// <summary>Idiomas que a vitrine pode oferecer (mesma lista do Nest).</summary>
public static class StoreLocales
{
    public const string Default = "pt-BR";

    public static readonly IReadOnlyList<string> All = ["pt-BR", "en-US", "es-419"];
}
