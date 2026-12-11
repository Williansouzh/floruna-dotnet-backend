using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Whatsapp;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record WhatsappTemplateRequest(string? Key, string? Name);

public sealed record UpdateWhatsappConfigRequest(
    string? WabaId, string? PhoneNumberId, string? DisplayNumber, string? AccessToken, IReadOnlyList<WhatsappTemplateRequest>? Templates, bool? Active);

public sealed record ConversationQueryParameters(string? State, int? Limit);

/// <summary>Canal WhatsApp da loja: a loja configura a credencial e enxerga o estado dos atendimentos.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/whatsapp")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Whatsapp)]
[RequiresCapability(Capabilities.ChannelManage)]
public sealed class WhatsappController(ISender sender) : ApiController
{
    /// <summary>Configuração do canal (sem o token).</summary>
    [HttpGet("config")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetWhatsappConfigQuery(), cancellationToken), Ok);

    /// <summary>Atualiza a configuração do canal. O token é guardado cifrado e nunca devolvido; ativar exige WABA, número e token.</summary>
    [HttpPut("config")]
    public async Task<IActionResult> Update(UpdateWhatsappConfigRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var templates = body.Templates?.Select(t => new WhatsappTemplateInput(t.Key, t.Name)).ToList();
        return FromResult(await sender.Send(new UpdateWhatsappConfigCommand(body.WabaId, body.PhoneNumberId, body.DisplayNumber, body.AccessToken, templates, body.Active), cancellationToken), Ok);
    }

    /// <summary>Conversas do canal e em que mãos elas estão.</summary>
    [HttpGet("conversations")]
    public async Task<IActionResult> Conversations([FromQuery] ConversationQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListConversationsQuery(query.State, query.Limit), cancellationToken), Ok);
    }
}
