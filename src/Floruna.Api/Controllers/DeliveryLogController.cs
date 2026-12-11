using Floruna.Application.Communications;
using Floruna.Application.Messaging;
using Floruna.Domain.Communications;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record NotificationLogParameters(string? State, string? OrderId, int? Limit);

public sealed record WebhookLogParameters(string? State, string? EventType, int? Limit);

/// <summary>Diagnóstico de entrega: o que saiu, o que falhou e por quê (mensagens ao cliente e webhooks).</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/delivery-log")]
[Authorize(Roles = Roles.Admins)]
public sealed class DeliveryLogController(ISender sender) : ApiController
{
    /// <summary>Mensagens ao cliente e seu estado de entrega (até 200, mais recentes primeiro).</summary>
    [HttpGet("notifications")]
    public async Task<IActionResult> Notifications([FromQuery] NotificationLogParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListNotificationLogQuery(query.State, query.OrderId, query.Limit), cancellationToken), Ok);
    }

    /// <summary>Tentativas de entrega de uma mensagem.</summary>
    [HttpGet("notifications/{id}/attempts")]
    public async Task<IActionResult> NotificationAttempts(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListDeliveryAttemptsQuery(DeliveryTargets.Notification, id), cancellationToken), Ok);

    /// <summary>Entregas de webhook e seu estado.</summary>
    [HttpGet("webhooks")]
    public async Task<IActionResult> Webhooks([FromQuery] WebhookLogParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListWebhookLogQuery(query.State, query.EventType, query.Limit), cancellationToken), Ok);
    }

    /// <summary>Tentativas de uma entrega de webhook.</summary>
    [HttpGet("webhooks/{id}/attempts")]
    public async Task<IActionResult> WebhookAttempts(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListDeliveryAttemptsQuery(DeliveryTargets.Webhook, id), cancellationToken), Ok);
}
