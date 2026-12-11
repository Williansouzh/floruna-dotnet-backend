using Floruna.Api.Security;
using Floruna.Application.Integrations;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record UpdateIntegrationRequest(string? WebhookUrl, bool? WebhookActive, IReadOnlyList<string>? WebhookEvents, bool? RotateSecret);

/// <summary>Configuração de webhooks da loja.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/integrations")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Integrations)]
[RequiresCapability(Capabilities.IntegrationsManage)]
public sealed class IntegrationsController(ISender sender) : ApiController
{
    /// <summary>Configuração de webhooks da loja.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetIntegrationQuery(), cancellationToken), Ok);

    /// <summary>Atualiza endpoint, eventos ou gira o segredo. O segredo novo aparece uma única vez, na resposta.</summary>
    [HttpPut]
    public async Task<IActionResult> Update(UpdateIntegrationRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateIntegrationCommand(body.WebhookUrl, body.WebhookActive, body.WebhookEvents, body.RotateSecret), cancellationToken), Ok);
    }
}
