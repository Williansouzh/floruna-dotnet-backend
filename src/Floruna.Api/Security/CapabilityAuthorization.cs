using System.Security.Claims;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;

namespace Floruna.Api.Security;

/// <summary>
/// <c>[RequiresCapability(Capabilities.TeamManage)]</c> (equivale ao <c>@RequireCapability</c> do Nest): o papel dá o padrão
/// e as concessões por usuário ajustam. Superadmin passa por definição.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequiresCapabilityAttribute(string capability) : AuthorizeAttribute, IAuthorizationRequirementData
{
    public string Capability { get; } = capability;

    public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new CapabilityRequirement(Capability)];
}

public sealed record CapabilityRequirement(string Capability) : IAuthorizationRequirement;

internal sealed class CapabilityHandler(IPermissionGrantRepository grants) : AuthorizationHandler<CapabilityRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, CapabilityRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        var role = context.User.FindFirstValue("role") ?? string.Empty;
        if (role == Roles.SuperAdmin)
        {
            context.Succeed(requirement);
            return;
        }

        if (!Guid.TryParse(context.User.FindFirstValue("sub"), out var userId))
        {
            return;
        }

        var effective = Capabilities.Effective(role, await grants.ListForUserAsync(new StaffUserId(userId), CancellationToken.None));
        if (effective.Contains(requirement.Capability))
        {
            context.Succeed(requirement);
        }
    }
}
