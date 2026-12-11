using Floruna.Api.Security;
using Floruna.Application.Identity;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record DecidePermissionRequest(string? Capability, string? Effect, string? Reason);

/// <summary>
/// Permissões da equipe. O papel define o padrão; aqui a loja ajusta pessoa a pessoa, sem promover alguém a dono
/// para liberar uma única ação. Negar vence o padrão; ninguém altera as próprias permissões.
/// </summary>
[Authorize(Roles = Roles.Admins)]
public sealed class PermissionsController(ISender sender) : ApiController
{
    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/permissions/catalog")]
    [ProducesResponseType<CapabilityCatalogResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Catalog(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCapabilityCatalogQuery(), cancellationToken), Ok);

    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/users/me/permissions")]
    [ProducesResponseType<MyPermissionsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetMyPermissionsQuery(CurrentUserId, User.FindFirst("role")!.Value), cancellationToken), Ok);

    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/users/{id:guid}/permissions")]
    [RequiresCapability(Capabilities.TeamManage)]
    [ProducesResponseType<EffectiveAccessResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Describe(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DescribePermissionsQuery(id), cancellationToken), Ok);

    [HttpPut(Contracts.ApiVersion.RoutePrefix + "/users/{id:guid}/permissions")]
    [RequiresCapability(Capabilities.TeamManage)]
    [ProducesResponseType<EffectiveAccessResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Decide(Guid id, DecidePermissionRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new DecidePermissionCommand(id, body.Capability, body.Effect, body.Reason, CurrentActor()), cancellationToken), Ok);
    }

    [HttpDelete(Contracts.ApiVersion.RoutePrefix + "/users/{id:guid}/permissions/{capability}")]
    [RequiresCapability(Capabilities.TeamManage)]
    [ProducesResponseType<EffectiveAccessResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Reset(Guid id, string capability, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ResetPermissionCommand(id, capability, CurrentActor()), cancellationToken), Ok);
}
