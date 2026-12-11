using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Production;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record AssemblyJobQueryParameters(string? State, string? DueDate);

public sealed record RecordWasteRequest(string? InventoryItemId, decimal? Quantity, string? Reason, string? Note, string? IdempotencyKey);

public sealed record TransitionAssemblyJobRequest(string? TargetState, string? Reason);

/// <summary>Painel da bancada: fila por data, separação de material, consumo, perdas e montagem.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/assembly-jobs")]
[Authorize(Roles = Roles.Admins)]
public sealed class AssemblyJobsController(ISender sender) : ApiController
{
    /// <summary>Fila de montagem, por estado e data prometida (até 200).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] AssemblyJobQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListAssemblyJobsQuery(query.State, query.DueDate), cancellationToken), Ok);
    }

    /// <summary>Job de montagem e o material separado, consumido e perdido.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetAssemblyJobQuery(id), cancellationToken), Ok);

    /// <summary>Separa o material da receita. Obrigatório sem saldo bloqueia o job.</summary>
    [HttpPost("{id:guid}/allocate")]
    [RequiresCapability(Capabilities.ProductionManage)]
    public async Task<IActionResult> Allocate(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new AllocateAssemblyJobCommand(id), cancellationToken), r => StatusCode(StatusCodes.Status201Created, r));

    /// <summary>Baixa os lotes por FEFO e congela o custo real; reenviar não gasta duas vezes.</summary>
    [HttpPost("{id:guid}/consume")]
    [RequiresCapability(Capabilities.ProductionManage)]
    public async Task<IActionResult> Consume(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ConsumeAssemblyJobCommand(id), cancellationToken), r => StatusCode(StatusCodes.Status201Created, r));

    /// <summary>Registra perda de material na bancada, com causa.</summary>
    [HttpPost("{id:guid}/waste")]
    [RequiresCapability(Capabilities.ProductionManage)]
    public async Task<IActionResult> Waste(Guid id, RecordWasteRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(
            await sender.Send(new RecordWasteCommand(id, body.InventoryItemId, body.Quantity, body.Reason, body.Note, body.IdempotencyKey, new ProductionActor(CurrentUserId)), cancellationToken),
            r => StatusCode(StatusCodes.Status201Created, r));
    }

    /// <summary>Inicia, conclui, bloqueia ou cancela a montagem.</summary>
    [HttpPatch("{id:guid}/state")]
    public async Task<IActionResult> Transition(Guid id, TransitionAssemblyJobRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new TransitionAssemblyJobCommand(id, body.TargetState, body.Reason), cancellationToken), Ok);
    }
}
