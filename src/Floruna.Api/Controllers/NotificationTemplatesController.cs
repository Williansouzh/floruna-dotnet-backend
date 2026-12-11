using Floruna.Api.Security;
using Floruna.Application.Communications;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record PublishTemplateRequest(string? Subject, string? Body);

/// <summary>Textos versionados das mensagens ao cliente.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/notification-templates")]
[Authorize(Roles = Roles.Admins)]
public sealed class NotificationTemplatesController(ISender sender) : ApiController
{
    /// <summary>Versão em uso de cada texto de comunicação.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListNotificationTemplatesQuery(), cancellationToken), Ok);

    /// <summary>Histórico de versões de um texto.</summary>
    [HttpGet("{key}/versions")]
    public async Task<IActionResult> Versions(string key, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListNotificationTemplateVersionsQuery(key), cancellationToken), Ok);

    /// <summary>Publica a próxima versão do texto. A anterior continua legível para as notificações já enviadas.</summary>
    [HttpPut("{key}")]
    [RequiresCapability(Capabilities.CommunicationsManage)]
    public async Task<IActionResult> Publish(string key, PublishTemplateRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new PublishNotificationTemplateCommand(key, body.Subject, body.Body, CurrentUserId), cancellationToken), Ok);
    }
}
