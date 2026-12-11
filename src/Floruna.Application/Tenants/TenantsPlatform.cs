using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Billing;
using Floruna.Application.Identity;
using Floruna.Application.Messaging;
using Floruna.Application.Platform;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Tenants;

// Operações de suporte reservadas ao plano de controle da plataforma (superadmin).

public sealed record TenantListItem(
    string Id, string Name, string Slug, string? CustomDomain, string Status, string Plan, string? PlanActivatedAt, bool OnboardingCompleted,
    string CreatedAt, TenantCounts Stats);

public sealed record PlatformSummaryResponse(int Tenants, int ProTenants, int Orders, int OrdersThisMonth, int Trials, int PastDue, int NewLast30d, long MrrCents);

public sealed record TenantListResponse(IReadOnlyList<TenantListItem> Tenants, int Total, int Page, int Limit, int Pages, PlatformSummaryResponse Summary);

/// <summary><c>GET /tenants</c>: lojas paginadas com contagens e o resumo da plataforma.</summary>
public sealed record ListTenantsQuery(int? Page, int? Limit) : IQuery<TenantListResponse>;

internal sealed class ListTenantsValidator : AbstractValidator<ListTenantsQuery>
{
    public ListTenantsValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1).When(x => x.Page is not null).WithMessage("page deve ser maior ou igual a 1.");
        RuleFor(x => x.Limit).InclusiveBetween(1, 100).When(x => x.Limit is not null).WithMessage("limit deve estar entre 1 e 100.");
    }
}

internal sealed class ListTenantsHandler(IPlatformQueries platform, IOptions<BillingSettings> billing, TimeProvider clock)
    : IQueryHandler<ListTenantsQuery, TenantListResponse>
{
    public async Task<Result<TenantListResponse>> Handle(ListTenantsQuery request, CancellationToken cancellationToken)
    {
        var page = request.Page ?? 1;
        var limit = request.Limit ?? 20;
        var now = clock.GetUtcNow();
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        var (items, total) = await platform.ListTenantsAsync(page, limit, cancellationToken);
        var summary = await platform.SummaryAsync(now, monthStart, billing.Value.Prices(), cancellationToken);
        var counts = await platform.CountsByTenantAsync([.. items.Select(t => t.Id)], monthStart, cancellationToken);

        return new TenantListResponse(
            [.. items.Select(t => new TenantListItem(
                t.Id.ToString(), t.Name, t.Slug.Value, t.CustomDomain, TenantResponse.ToContract(t.Status), TenantResponse.ToContract(t.Plan),
                TenantResponse.Iso(t.PlanActivatedAt), t.OnboardingCompleted, TenantResponse.Iso(t.CreatedAt)!,
                counts.GetValueOrDefault(t.Id, TenantCounts.Empty)))],
            total, page, limit, (int)Math.Ceiling(total / (double)limit),
            new PlatformSummaryResponse(summary.Tenants, summary.ProTenants, summary.Orders, summary.OrdersThisMonth, summary.Trials, summary.PastDue, summary.NewLast30d, summary.MrrCents));
    }
}

public sealed record CustomDomainItem(string Domain, string Slug, string? VerifiedAt);

public sealed record CustomDomainListResponse(IReadOnlyList<CustomDomainItem> Domains, int Total, int Page, int Limit, int Pages);

/// <summary><c>GET /tenants/custom-domains</c>: domínios verificados, consumidos pelo sincronizador de TLS.</summary>
public sealed record ListCustomDomainsQuery(int? Page, int? Limit) : IQuery<CustomDomainListResponse>;

internal sealed class ListCustomDomainsValidator : AbstractValidator<ListCustomDomainsQuery>
{
    public ListCustomDomainsValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1).When(x => x.Page is not null).WithMessage("page deve ser maior ou igual a 1.");
        RuleFor(x => x.Limit).InclusiveBetween(1, 100).When(x => x.Limit is not null).WithMessage("limit deve estar entre 1 e 100.");
    }
}

internal sealed class ListCustomDomainsHandler(IPlatformQueries platform) : IQueryHandler<ListCustomDomainsQuery, CustomDomainListResponse>
{
    public async Task<Result<CustomDomainListResponse>> Handle(ListCustomDomainsQuery request, CancellationToken cancellationToken)
    {
        var page = request.Page ?? 1;
        var limit = request.Limit ?? 100;
        var (items, total) = await platform.ListVerifiedDomainsAsync(page, limit, cancellationToken);
        return new CustomDomainListResponse(
            [.. items.Select(t => new CustomDomainItem(t.CustomDomain!, t.Slug.Value, TenantResponse.Iso(t.CustomDomainVerifiedAt)))],
            total, page, limit, (int)Math.Ceiling(total / (double)limit));
    }
}

/// <summary><c>PATCH /tenants/{id}</c>: o suporte ajusta nome, status, plano e domínio de uma loja.</summary>
/// <param name="CustomDomain">Vazio remove; preenchido concede o domínio já verificado (o suporte responde por ele).</param>
public sealed record UpdateTenantCommand(Guid Id, string? Name, string? Status, string? Plan, string? CustomDomain) : ICommand<TenantResponse>;

internal sealed class UpdateTenantValidator : AbstractValidator<UpdateTenantCommand>
{
    public UpdateTenantValidator()
    {
        RuleFor(x => x.Name).MinimumLength(2).MaximumLength(80).When(x => x.Name is not null).WithMessage("O nome da loja deve ter entre 2 e 80 caracteres.");
        RuleFor(x => x.Status).Must(s => s is null or "active" or "suspended").WithMessage("status inválido (active ou suspended).");
        RuleFor(x => x.Plan).Must(p => p is null or "free" or "essential" or "pro" or "complete").WithMessage("plan inválido.");
        RuleFor(x => x.CustomDomain).MaximumLength(120).WithMessage("customDomain deve ter no máximo 120 caracteres.");
    }
}

internal sealed class UpdateTenantHandler(
    TenantContext tenantContext, ITenantRepository tenants, PlanReconciler reconciler, IUnitOfWork unitOfWork, ITenantResolver resolver, IOptions<PlatformSettings> platform, TimeProvider clock)
    : ICommandHandler<UpdateTenantCommand, TenantResponse>
{
    public async Task<Result<TenantResponse>> Handle(UpdateTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.GetByIdAsync(new TenantId(request.Id), cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        if (request.Name is not null && tenant.Rename(request.Name) is { IsFailure: true } renamed)
        {
            return renamed.Error;
        }

        if (request.Status == "suspended")
        {
            tenant.Suspend();
        }
        else if (request.Status == "active")
        {
            tenant.Reactivate();
        }

        if (request.CustomDomain is { } custom)
        {
            if (custom.Length == 0)
            {
                tenant.RemoveCustomDomain();
            }
            else
            {
                var domain = CustomDomainName.Create(custom, platform.Value.Domain);
                if (domain.IsFailure)
                {
                    return domain.Error;
                }

                tenant.GrantCustomDomain(domain.Value, now);
            }
        }

        if (request.Plan is { } plan)
        {
            var target = Enum.Parse<TenantPlan>(plan, ignoreCase: true);
            tenant.SetPlan(target, tenant.SubscriptionId, now);
            await reconciler.ReconcileAsync(tenant, target, now, cancellationToken);
        }

        try
        {
            // O rebaixamento mexe em dados DA LOJA alvo (pagamento): grava no contexto dela, não no do superadmin
            // (o interceptor de tenant bloqueia, com razão, alteração de dado de outra loja).
            using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(now), tenant.TimeZone)))
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
        }
        catch (UniqueConstraintViolationException)
        {
            return CustomDomainErrors.TakenByAnotherStore;
        }

        resolver.Invalidate();
        return TenantResponse.From(tenant, now);
    }
}

public sealed record TenantPurgeResponse(string TenantId, string Slug, IReadOnlyDictionary<string, int> Deleted);

/// <summary>
/// <c>DELETE /tenants/{id}?confirm={slug}</c>: exclusão definitiva (LGPD/encerramento). Só com a loja SUSPENSA e com o
/// slug confirmado: nunca alcançável com um clique.
/// </summary>
public sealed record PurgeTenantCommand(Guid Id, string? Confirm) : ICommand<TenantPurgeResponse>;

internal sealed class PurgeTenantHandler(ITenantRepository tenants, IPlatformQueries platform, ITenantResolver resolver)
    : ICommandHandler<PurgeTenantCommand, TenantPurgeResponse>
{
    public async Task<Result<TenantPurgeResponse>> Handle(PurgeTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.GetByIdAsync(new TenantId(request.Id), cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        if (tenant.Status != TenantStatus.Suspended)
        {
            return TenantErrors.MustSuspendBeforePurge;
        }

        if (request.Confirm != tenant.Slug.Value)
        {
            return TenantErrors.PurgeNotConfirmed;
        }

        var deleted = await platform.PurgeTenantAsync(tenant.Id, cancellationToken);
        resolver.Invalidate();
        return new TenantPurgeResponse(tenant.Id.ToString(), tenant.Slug.Value, deleted);
    }
}

/// <summary><c>GET /tenants/{id}/users</c>: equipe de uma loja (suporte).</summary>
public sealed record ListTenantUsersQuery(Guid Id) : IQuery<TeamResponse>;

internal sealed class ListTenantUsersHandler(TenantContext tenantContext, ITenantRepository tenants, IStaffUserRepository users, TimeProvider clock)
    : IQueryHandler<ListTenantUsersQuery, TeamResponse>
{
    public async Task<Result<TeamResponse>> Handle(ListTenantUsersQuery request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.GetByIdAsync(new TenantId(request.Id), cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(clock.GetUtcNow()), tenant.TimeZone)))
        {
            return new TeamResponse([.. (await users.ListAsync(cancellationToken)).Select(TeamMemberResponse.From)]);
        }
    }
}

public sealed record OkResponse(bool Ok);

/// <summary><c>PATCH /tenants/{id}/users/{userId}/password</c>: o suporte redefine a senha de um admin (revoga as sessões dele).</summary>
public sealed record ResetTenantUserPasswordCommand(Guid TenantId, Guid UserId, string Password) : ICommand<OkResponse>;

internal sealed class ResetTenantUserPasswordValidator : AbstractValidator<ResetTenantUserPasswordCommand>
{
    public ResetTenantUserPasswordValidator()
    {
        RuleFor(x => x.Password).MinimumLength(12).WithMessage("A senha deve ter no mínimo 12 caracteres.");
        RuleFor(x => x.Password).MaximumLength(72).WithMessage("A senha deve ter no máximo 72 caracteres.");
    }
}

internal sealed class ResetTenantUserPasswordHandler(
    TenantContext tenantContext, ITenantRepository tenants, IStaffUserRepository users, IPasswordHasher hasher, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<ResetTenantUserPasswordCommand, OkResponse>
{
    public async Task<Result<OkResponse>> Handle(ResetTenantUserPasswordCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.GetByIdAsync(new TenantId(request.TenantId), cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.UserNotInTenant;
        }

        using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(clock.GetUtcNow()), tenant.TimeZone)))
        {
            var user = await users.GetByIdAsync(new StaffUserId(request.UserId), cancellationToken);
            if (user is null)
            {
                return TenantErrors.UserNotInTenant;
            }

            user.ChangePasswordHash(hasher.Hash(request.Password));
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return new OkResponse(true);
        }
    }
}
