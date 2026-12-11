using Floruna.Api.Security;
using Floruna.Application.Inventory;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

/// <summary>
/// Conferência de estoque (<c>/stock/reconciliation-runs</c>): pede, acompanha e lê as diferenças. Não existe rota de
/// correção: reparo de saldo é decisão de negócio, não efeito de endpoint.
/// </summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/stock/reconciliation-runs")]
[Authorize(Roles = Roles.Admins)]
public sealed class StockReconciliationController(ISender sender) : ApiController
{
    [HttpPost]
    [RequiresCapability(Capabilities.InventoryReconcile)]
    [ProducesResponseType<StockReconciliationRunEnvelope>(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RequestRun(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RequestStockReconciliationCommand(CurrentUserId), cancellationToken), run => StatusCode(StatusCodes.Status202Accepted, run));

    /// <summary>Últimas conferências da loja.</summary>
    [HttpGet]
    [ProducesResponseType<StockReconciliationRunList>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListStockReconciliationRunsQuery(), cancellationToken), Ok);

    /// <summary>Resultado de uma conferência e suas diferenças.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<StockReconciliationReport>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Report(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetStockReconciliationReportQuery(id), cancellationToken), Ok);
}
