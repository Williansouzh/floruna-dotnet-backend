using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Domain.Audit;
using Floruna.Domain.Identity;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Identity;

public sealed record CapabilityResponse(string Capability, string Label);

public sealed record CapabilityCatalogResponse(IReadOnlyList<CapabilityResponse> Capabilities);

public sealed record MyPermissionsResponse(string Role, IReadOnlyList<string> Capabilities);

public sealed record GrantResponse(string Capability, string Effect, string Reason);

public sealed record EffectiveAccessResponse(string Role, IReadOnlyList<string> Capabilities, IReadOnlyList<GrantResponse> Grants);

/// <summary><c>GET /permissions/catalog</c>.</summary>
public sealed record GetCapabilityCatalogQuery : IQuery<CapabilityCatalogResponse>;

/// <summary><c>GET /users/me/permissions</c>: o que o usuário do token pode, já com as concessões da loja.</summary>
public sealed record GetMyPermissionsQuery(Guid UserId, string Role) : IQuery<MyPermissionsResponse>;

/// <summary><c>GET /users/:id/permissions</c>.</summary>
public sealed record DescribePermissionsQuery(Guid UserId) : IQuery<EffectiveAccessResponse>;

/// <summary><c>PUT /users/:id/permissions</c>: concede (allow) ou nega (deny); negar vence o padrão do papel.</summary>
public sealed record DecidePermissionCommand(Guid UserId, string? Capability, string? Effect, string? Reason, AuditActor Actor)
    : ICommand<EffectiveAccessResponse>;

/// <summary><c>DELETE /users/:id/permissions/:capability</c>: devolve a capability ao padrão do papel.</summary>
public sealed record ResetPermissionCommand(Guid UserId, string Capability, AuditActor Actor) : ICommand<EffectiveAccessResponse>;

internal sealed class DecidePermissionValidator : AbstractValidator<DecidePermissionCommand>
{
    public DecidePermissionValidator()
    {
        RuleFor(x => x.Capability).Must(Capabilities.IsKnown).WithMessage("capability inválida");
        RuleFor(x => x.Effect).Must(e => e is "allow" or "deny").WithMessage("effect deve ser allow ou deny");
        RuleFor(x => x.Reason).MaximumLength(200);
    }
}

internal static class PermissionMapping
{
    public static EffectiveAccessResponse Describe(StaffUser user, IReadOnlyList<PermissionGrant> grants) =>
        new(user.Role,
            [.. Capabilities.Effective(user.Role, grants).Order(StringComparer.Ordinal)],
            [.. grants.OrderBy(g => g.Capability, StringComparer.Ordinal)
                .Select(g => new GrantResponse(g.Capability, g.Effect == GrantEffect.Allow ? "allow" : "deny", g.Reason))]);
}

internal sealed class PermissionQueryHandlers(IStaffUserRepository users, IPermissionGrantRepository grants)
    : IQueryHandler<GetCapabilityCatalogQuery, CapabilityCatalogResponse>,
      IQueryHandler<GetMyPermissionsQuery, MyPermissionsResponse>,
      IQueryHandler<DescribePermissionsQuery, EffectiveAccessResponse>
{
    public Task<Result<CapabilityCatalogResponse>> Handle(GetCapabilityCatalogQuery request, CancellationToken cancellationToken) =>
        Task.FromResult<Result<CapabilityCatalogResponse>>(new CapabilityCatalogResponse([.. Capabilities.Catalog.Select(c => new CapabilityResponse(c.Code, c.Label))]));

    public async Task<Result<MyPermissionsResponse>> Handle(GetMyPermissionsQuery request, CancellationToken cancellationToken)
    {
        var mine = request.Role == Roles.SuperAdmin ? [] : await grants.ListForUserAsync(new StaffUserId(request.UserId), cancellationToken);
        return new MyPermissionsResponse(request.Role, [.. Capabilities.Effective(request.Role, mine).Order(StringComparer.Ordinal)]);
    }

    public async Task<Result<EffectiveAccessResponse>> Handle(DescribePermissionsQuery request, CancellationToken cancellationToken)
    {
        var user = await users.GetByIdAsync(new StaffUserId(request.UserId), cancellationToken);
        if (user is null || user.Role == Roles.SuperAdmin)
        {
            return TeamPolicy.MemberNotFound;
        }

        return PermissionMapping.Describe(user, await grants.ListForUserAsync(user.Id, cancellationToken));
    }
}

internal sealed class DecidePermissionHandler(
    ITenantContext tenantContext,
    IStaffUserRepository users,
    IPermissionGrantRepository grants,
    IAuditRepository audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : ICommandHandler<DecidePermissionCommand, EffectiveAccessResponse>
{
    public async Task<Result<EffectiveAccessResponse>> Handle(DecidePermissionCommand request, CancellationToken cancellationToken)
    {
        var target = await users.GetByIdAsync(new StaffUserId(request.UserId), cancellationToken);
        if (target is null || target.Role == Roles.SuperAdmin)
        {
            return TeamPolicy.MemberNotFound;
        }

        // Duas travas contra lockout: ninguém decide sobre a própria permissão e o dono não perde a gestão da equipe.
        if (request.Actor.UserId == request.UserId)
        {
            return PermissionErrors.CannotChangeOwn;
        }

        var effect = request.Effect == "allow" ? GrantEffect.Allow : GrantEffect.Deny;
        if (effect == GrantEffect.Deny && request.Capability == Capabilities.TeamManage && target.Role == Roles.Master)
        {
            return PermissionErrors.OwnerKeepsTeamManagement;
        }

        var now = clock.GetUtcNow();
        var existing = await grants.GetAsync(target.Id, request.Capability!, cancellationToken);
        if (existing is null)
        {
            grants.Add(PermissionGrant.Create(tenantContext.RequiredTenantId, target.Id, request.Capability!, effect, request.Actor.UserId, request.Reason, now));
        }
        else
        {
            existing.Decide(effect, request.Actor.UserId, request.Reason, now);
        }

        audit.Add(AuditEntry.Record(tenantContext.RequiredTenantId, AuditActions.TeamChanged, request.Actor, "user", target.Id.ToString(),
            $"Permissão {request.Capability} {(effect == GrantEffect.Allow ? "concedida a" : "negada a")} {target.Email.Value}", now));
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Error.Conflict("CONFLICT", "A permissão foi alterada por outra pessoa. Tente de novo.");
        }

        return PermissionMapping.Describe(target, await grants.ListForUserAsync(target.Id, cancellationToken));
    }
}

internal sealed class ResetPermissionHandler(
    ITenantContext tenantContext,
    IStaffUserRepository users,
    IPermissionGrantRepository grants,
    IAuditRepository audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : ICommandHandler<ResetPermissionCommand, EffectiveAccessResponse>
{
    public async Task<Result<EffectiveAccessResponse>> Handle(ResetPermissionCommand request, CancellationToken cancellationToken)
    {
        if (request.Actor.UserId == request.UserId)
        {
            return PermissionErrors.CannotChangeOwn;
        }

        var target = await users.GetByIdAsync(new StaffUserId(request.UserId), cancellationToken);
        if (target is null || target.Role == Roles.SuperAdmin)
        {
            return TeamPolicy.MemberNotFound;
        }

        if (!Capabilities.IsKnown(request.Capability))
        {
            return PermissionErrors.UnknownCapability;
        }

        var existing = await grants.GetAsync(target.Id, request.Capability, cancellationToken);
        if (existing is not null)
        {
            grants.Remove(existing);
            audit.Add(AuditEntry.Record(tenantContext.RequiredTenantId, AuditActions.TeamChanged, request.Actor, "user", target.Id.ToString(),
                $"Permissão {request.Capability} de {target.Email.Value} voltou ao padrão do papel", clock.GetUtcNow()));
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return PermissionMapping.Describe(target, await grants.ListForUserAsync(target.Id, cancellationToken));
    }
}
