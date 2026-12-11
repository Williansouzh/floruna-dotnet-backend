using System.Text.Json.Nodes;
using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Settings;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

/// <summary>
/// Configuração da loja: tema, seções da home, contato e regras de checkout (<c>/settings</c> do Nest).
/// A configuração de pagamento tem recurso próprio em <c>/settings/payments</c>, mas os mesmos campos também
/// são aceitos e devolvidos aqui, como o front espera.
/// </summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/settings")]
public sealed class SettingsController(ISender sender) : ApiController
{
    /// <summary>Configurações públicas (a vitrine lê em toda página). Sem token do gateway nem e-mails internos.</summary>
    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType<SettingsEnvelope>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPublicSettingsQuery(), cancellationToken), Ok);

    /// <summary>Configurações administrativas: indica se há token do gateway sem expor o segredo.</summary>
    [HttpGet("admin")]
    [Authorize(Roles = Roles.Admins)]
    [ProducesResponseType<SettingsEnvelope>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAdmin(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetAdminSettingsQuery(), cancellationToken), Ok);

    /// <summary>Atualização parcial: campos ausentes não mudam; o tema é mesclado por campo.</summary>
    [HttpPut]
    [Authorize(Roles = Roles.Admins)]
    [RequiresCapability(Capabilities.SettingsManage)]
    [ProducesResponseType<SettingsEnvelope>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update([FromBody] JsonObject body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateStoreSettingsCommand(body, CurrentActor()), cancellationToken), Ok);
    }
}
