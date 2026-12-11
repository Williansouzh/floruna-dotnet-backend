using Floruna.Application.Fulfillments;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record FulfillmentQueryParameters(string? State);

public sealed record TransitionFulfillmentRequest(string? TargetState, string? ExpectedState, string? IdempotencyKey, string? Reason, string? Courier, string? TrackingCode);

/// <summary>Operação de execução: agendar, despachar, entregar e registrar falha. Cada transição também projeta na venda.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/fulfillments")]
[Authorize(Roles = Roles.Admins)]
public sealed class FulfillmentsController(ISender sender) : ApiController
{
    /// <summary>Execuções da loja, por estado.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] FulfillmentQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListFulfillmentsQuery(query.State), cancellationToken), Ok);
    }

    /// <summary>Execução e suas tarefas de entrega.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFulfillmentQuery(id), cancellationToken), Ok);

    /// <summary>Move a execução. Reenvio da mesma chave não repete efeito; sair para entrega e entregar projetam no pedido.</summary>
    [HttpPatch("{id:guid}/state")]
    public async Task<IActionResult> Transition(Guid id, TransitionFulfillmentRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var role = User.FindFirst("role")?.Value ?? string.Empty;
        return FromResult(
            await sender.Send(new TransitionFulfillmentCommand(id, body.TargetState, body.ExpectedState, body.IdempotencyKey, body.Reason, body.Courier, body.TrackingCode, CurrentUserId, role), cancellationToken),
            Ok);
    }
}
