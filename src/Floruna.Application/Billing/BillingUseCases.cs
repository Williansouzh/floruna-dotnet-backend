using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Tenants;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Billing;

/// <summary>Assinatura recorrente na conta de pagamento da PLATAFORMA (Mercado Pago preapproval).</summary>
public interface IPlatformSubscriptionGateway
{
    Task<Result<SubscriptionCheckout>> CreateAsync(string accessToken, SubscriptionRequest request, CancellationToken cancellationToken);

    /// <summary>Muda reason/valor da assinatura existente (evita duas cobranças paralelas ao trocar de plano).</summary>
    Task<Result> UpdateAsync(string accessToken, string subscriptionId, string reason, long amountCents, CancellationToken cancellationToken);

    /// <summary>Cancela no gateway. Assinatura já cancelada ou inexistente conta como sucesso.</summary>
    Task<Result> CancelAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken);

    Task<Result<SubscriptionInfo>> GetAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken);
}

public sealed record SubscriptionRequest(string Reason, string ExternalReference, string PayerEmail, string BackUrl, long AmountCents);

public sealed record SubscriptionCheckout(string Id, string CheckoutUrl);

/// <param name="Status">pending, authorized, paused, cancelled...</param>
public sealed record SubscriptionInfo(string Id, string Status, string? ExternalReference);

public static class BillingErrors
{
    public static readonly Error Unavailable = Error.Validation("VALIDATION_ERROR", "Assinaturas indisponíveis no momento — contate o suporte da plataforma.");

    public static readonly Error AlreadyFree = Error.Validation("VALIDATION_ERROR", "Esta loja já está no plano Grátis.");

    public static readonly Error ManagedByPlatform = Error.Validation("VALIDATION_ERROR", "Seu plano é gerenciado pela plataforma — fale com o suporte para alterá-lo.");

    public static Error AlreadyOn(TenantPlan plan) => Error.Validation("VALIDATION_ERROR", $"Esta loja já está no plano {PlanLabels.For(plan)}.");
}

public static class PlanLabels
{
    public static string For(TenantPlan plan) => plan switch
    {
        TenantPlan.Essential => "Essencial",
        TenantPlan.Pro => "Profissional",
        TenantPlan.Complete => "Completo",
        _ => "Grátis",
    };
}

public sealed record PlansResponse(
    long ProPlanPrice, IReadOnlyDictionary<string, long> Prices, IReadOnlyDictionary<string, PlanLimitsResponse> Plans, IReadOnlyDictionary<string, string> Labels);

/// <summary><c>GET /billing/plans</c> (público): tabela de planos da landing de vendas.</summary>
public sealed record GetPlansQuery : IQuery<PlansResponse>;

internal sealed class GetPlansHandler(IOptions<BillingSettings> billing) : IQueryHandler<GetPlansQuery, PlansResponse>
{
    public Task<Result<PlansResponse>> Handle(GetPlansQuery request, CancellationToken cancellationToken)
    {
        var plans = Enum.GetValues<TenantPlan>();
        Result<PlansResponse> response = new PlansResponse(
            billing.Value.ProPlanPriceCents,
            plans.ToDictionary(p => TenantResponse.ToContract(p), billing.Value.PriceOf),
            plans.ToDictionary(p => TenantResponse.ToContract(p), p => PlanLimitsResponse.From(PlanCatalog.For(p))),
            plans.ToDictionary(p => TenantResponse.ToContract(p), PlanLabels.For));
        return Task.FromResult(response);
    }
}

public sealed record BillingStatusResponse(
    string Plan, string EffectivePlan, string PlanLabel, string? PlanActivatedAt, PlanLimitsResponse Limits, long ProPlanPrice,
    IReadOnlyDictionary<string, long> Prices, bool BillingEnabled, bool HasActiveSubscription, bool InTrial, string? TrialEndsAt,
    int? TrialDaysLeft, string? PastDueSince, int? GraceDaysLeft);

/// <summary><c>GET /billing/status</c>: plano atual da loja, limites, teste grátis e carência de inadimplência.</summary>
public sealed record GetBillingStatusQuery : IQuery<BillingStatusResponse>;

internal sealed class GetBillingStatusHandler(ITenantContext context, ITenantRepository tenants, IOptions<BillingSettings> billing, TimeProvider clock)
    : IQueryHandler<GetBillingStatusQuery, BillingStatusResponse>
{
    public async Task<Result<BillingStatusResponse>> Handle(GetBillingStatusQuery request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        var effective = tenant.EffectivePlan(now);
        var settings = billing.Value;

        // Os dias restantes são calculados AQUI e não no cliente: relógio no render do front produz UI instável.
        int? trialDaysLeft = tenant.TrialEndsAt is { } ends ? Math.Max(0, (int)Math.Ceiling((ends - now).TotalDays)) : null;
        int? graceDaysLeft = tenant.PastDueSince is { } since ? Math.Max(0, Tenant.DunningGraceDays - (int)Math.Floor((now - since).TotalDays)) : null;

        return new BillingStatusResponse(
            TenantResponse.ToContract(tenant.Plan), TenantResponse.ToContract(effective), PlanLabels.For(effective),
            TenantResponse.Iso(tenant.PlanActivatedAt), PlanLimitsResponse.From(PlanCatalog.For(effective)), settings.ProPlanPriceCents,
            settings.Prices().ToDictionary(p => TenantResponse.ToContract(p.Key), p => p.Value),
            settings.PlatformAccessToken.Length > 0, tenant.SubscriptionId is not null, tenant.InTrial(now), TenantResponse.Iso(tenant.TrialEndsAt),
            trialDaysLeft, TenantResponse.Iso(tenant.PastDueSince), graceDaysLeft);
    }
}

public sealed record BillingEventResponse(string Id, string Type, long? AmountCents, string CreatedAt, string UpdatedAt);

public sealed record BillingHistoryResponse(IReadOnlyList<BillingEventResponse> Events);

internal static class BillingEventContract
{
    public static string Name(BillingEventType type) => type switch
    {
        BillingEventType.SubscriptionActivated => "subscription_activated",
        BillingEventType.PaymentRecovered => "payment_recovered",
        BillingEventType.PaymentFailed => "payment_failed",
        BillingEventType.SubscriptionCanceled => "subscription_canceled",
        _ => "downgraded",
    };
}

/// <summary><c>GET /billing/history</c>: histórico de cobrança (50 mais recentes).</summary>
public sealed record GetBillingHistoryQuery : IQuery<BillingHistoryResponse>;

internal sealed class GetBillingHistoryHandler(IBillingEventRepository events) : IQueryHandler<GetBillingHistoryQuery, BillingHistoryResponse>
{
    public async Task<Result<BillingHistoryResponse>> Handle(GetBillingHistoryQuery request, CancellationToken cancellationToken) =>
        new BillingHistoryResponse([.. (await events.ListRecentAsync(50, cancellationToken)).Select(e =>
            new BillingEventResponse(e.Id.ToString(), BillingEventContract.Name(e.Type), e.AmountCents, TenantResponse.Iso(e.CreatedAt)!, TenantResponse.Iso(e.CreatedAt)!))]);
}

/// <param name="CheckoutUrl">Quando a assinatura nova precisa do checkout do gateway.</param>
/// <param name="Changed">Quando a assinatura existente foi alterada no ato.</param>
public sealed record UpgradeResponse(string? CheckoutUrl, bool? Changed);

/// <summary><c>POST /billing/upgrade</c>: inicia ou altera a assinatura de um plano pago.</summary>
public sealed record ChangePlanCommand(string PayerEmail, string Plan) : ICommand<UpgradeResponse>;

internal sealed class ChangePlanValidator : AbstractValidator<ChangePlanCommand>
{
    public ChangePlanValidator() =>
        RuleFor(x => x.Plan).Must(p => p is "essential" or "pro" or "complete").WithMessage("plan deve ser essential, pro ou complete.");
}

internal sealed class ChangePlanHandler(
    ITenantContext context, ITenantRepository tenants, IPlatformSubscriptionGateway gateway, IOptions<BillingSettings> billing, PlanReconciler reconciler,
    IBillingEventRepository events, IUnitOfWork unitOfWork, ITenantResolver resolver, TimeProvider clock) : ICommandHandler<ChangePlanCommand, UpgradeResponse>
{
    public async Task<Result<UpgradeResponse>> Handle(ChangePlanCommand request, CancellationToken cancellationToken)
    {
        var settings = billing.Value;
        if (settings.PlatformAccessToken.Length == 0)
        {
            return BillingErrors.Unavailable;
        }

        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var target = Enum.Parse<TenantPlan>(request.Plan, ignoreCase: true);

        // Compara com o plano CONTRATADO, não com o efetivo: quem está no teste grátis PRECISA conseguir assinar.
        if (tenant.Plan == target)
        {
            return BillingErrors.AlreadyOn(target);
        }

        var now = clock.GetUtcNow();
        var amount = settings.PriceOf(target);
        var reason = $"Plano {PlanLabels.For(target)} — {tenant.Name}";

        // Uma loja paga mantém UMA assinatura: alterar o valor da existente evita duas cobranças paralelas.
        if (tenant.SubscriptionId is { } existing)
        {
            var updated = await gateway.UpdateAsync(settings.PlatformAccessToken, existing, reason, amount, cancellationToken);
            if (updated.IsFailure)
            {
                return updated.Error;
            }

            var previousEffective = tenant.EffectivePlan(now);
            tenant.SetPlan(target, existing, now);
            if (target < previousEffective)
            {
                await reconciler.ReconcileAsync(tenant, target, now, cancellationToken);
            }

            events.Add(BillingEvent.Record(tenant.Id, BillingEventType.SubscriptionActivated, amount, now));
            await unitOfWork.SaveChangesAsync(cancellationToken);
            resolver.Invalidate();
            return new UpgradeResponse(null, true);
        }

        var created = await gateway.CreateAsync(
            settings.PlatformAccessToken,
            new SubscriptionRequest(reason, tenant.Id.ToString(), request.PayerEmail, $"{settings.FrontendUrl}/admin/plano", amount),
            cancellationToken);
        if (created.IsFailure)
        {
            return created.Error;
        }

        tenant.AwaitSubscription(created.Value.Id, target);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new UpgradeResponse(created.Value.CheckoutUrl, null);
    }
}

/// <summary><c>POST /billing/cancel</c>: cancela a assinatura no gateway e rebaixa para o plano Grátis na hora.</summary>
public sealed record CancelSubscriptionCommand : ICommand<OkResponse>;

internal sealed class CancelSubscriptionHandler(
    ITenantContext context, ITenantRepository tenants, IPlatformSubscriptionGateway gateway, IOptions<BillingSettings> billing, PlanReconciler reconciler,
    IBillingEventRepository events, IUnitOfWork unitOfWork, ITenantResolver resolver, TimeProvider clock) : ICommandHandler<CancelSubscriptionCommand, OkResponse>
{
    public async Task<Result<OkResponse>> Handle(CancelSubscriptionCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        if (tenant.Plan == TenantPlan.Free)
        {
            return BillingErrors.AlreadyFree;
        }

        // Lojas promovidas à mão (sem assinatura) são geridas pela plataforma: cancelamento self-service não se aplica.
        if (tenant.SubscriptionId is not { } id || billing.Value.PlatformAccessToken.Length == 0)
        {
            return BillingErrors.ManagedByPlatform;
        }

        var cancelled = await gateway.CancelAsync(billing.Value.PlatformAccessToken, id, cancellationToken);
        if (cancelled.IsFailure)
        {
            return cancelled.Error;
        }

        var now = clock.GetUtcNow();
        tenant.SetPlan(TenantPlan.Free, null, now);
        await reconciler.ReconcileAsync(tenant, TenantPlan.Free, now, cancellationToken);
        events.Add(BillingEvent.Record(tenant.Id, BillingEventType.SubscriptionCanceled, null, now));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        resolver.Invalidate();
        return new OkResponse(true);
    }
}

/// <summary>
/// <c>POST /billing/webhook</c>: aviso de assinatura do gateway. SEMPRE responde 200. O conteúdo não é confiável:
/// só o id vale, e o estado real é consultado no gateway (verify-by-fetch).
/// </summary>
public sealed record ReceiveSubscriptionWebhookCommand(string? Type, string? Action, string? SubscriptionId) : ICommand;

internal sealed class ReceiveSubscriptionWebhookHandler(
    TenantContext tenantContext, ITenantRepository tenants, IPlatformSubscriptionGateway gateway, IOptions<BillingSettings> billing,
    IBillingEventRepository events, IUnitOfWork unitOfWork, ITenantResolver resolver, TimeProvider clock) : ICommandHandler<ReceiveSubscriptionWebhookCommand>
{
    public async Task<Result> Handle(ReceiveSubscriptionWebhookCommand request, CancellationToken cancellationToken)
    {
        var isPreapproval = request.Type == "subscription_preapproval" || (request.Action ?? string.Empty).StartsWith("subscription_preapproval", StringComparison.Ordinal);
        var settings = billing.Value;
        if (!isPreapproval || string.IsNullOrEmpty(request.SubscriptionId) || settings.PlatformAccessToken.Length == 0)
        {
            return Result.Success();
        }

        var fetched = await gateway.GetAsync(settings.PlatformAccessToken, request.SubscriptionId, cancellationToken);
        if (fetched.IsFailure)
        {
            return Result.Success();
        }

        var info = fetched.Value;
        var tenant = Guid.TryParse(info.ExternalReference, out var tenantGuid) ? await tenants.GetByIdAsync(new TenantId(tenantGuid), cancellationToken) : null;
        tenant ??= await tenants.GetBySubscriptionIdAsync(request.SubscriptionId, cancellationToken);
        if (tenant is null)
        {
            return Result.Success();
        }

        var now = clock.GetUtcNow();
        using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(now), tenant.TimeZone)))
        {
            if (info.Status == "authorized")
            {
                var target = tenant.PendingPlan ?? TenantPlan.Pro;
                if (tenant.Plan != target)
                {
                    tenant.SetPlan(target, request.SubscriptionId, now);
                    events.Add(BillingEvent.Record(tenant.Id, BillingEventType.SubscriptionActivated, settings.PriceOf(target), now));
                }
                else if (tenant.PastDueSince is not null)
                {
                    // Pagamento voltou a passar dentro da graça: encerra a inadimplência.
                    tenant.ClearPastDue();
                    events.Add(BillingEvent.Record(tenant.Id, BillingEventType.PaymentRecovered, settings.PriceOf(tenant.Plan), now));
                }
            }
            else if (info.Status is "cancelled" or "paused" && tenant.Plan != TenantPlan.Free && tenant.PastDueSince is null)
            {
                // Cobrança falhou. NÃO rebaixa aqui: a loja entra em inadimplência e mantém os recursos pelo período de graça.
                // Um cartão vencido não pode derrubar o gateway da floricultura no meio do Dia das Mães.
                tenant.MarkPastDue(now);
                events.Add(BillingEvent.Record(tenant.Id, BillingEventType.PaymentFailed, null, now));
            }

            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        resolver.Invalidate();
        return Result.Success();
    }
}
