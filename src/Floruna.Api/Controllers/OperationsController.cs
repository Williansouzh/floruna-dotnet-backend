using Floruna.Application.Messaging;
using Floruna.Application.Operations;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

/// <summary>Parâmetros de <c>GET /operations/logs</c>; o texto livre chega como veio, como no Nest.</summary>
public sealed record AppLogQueryParameters(string? Page, string? Limit, string? Level, string? Context, string? Tenant, string? Q);

/// <summary>Observabilidade da plataforma (somente superadmin): métricas do processo e avisos/erros recentes de todas as lojas.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/operations")]
[Authorize(Roles = Roles.SuperAdmin)]
public sealed class OperationsController(ISender sender) : ApiController
{
    /// <summary>Métricas RED do processo da API (contadores reiniciam com o processo).</summary>
    [HttpGet("metrics")]
    public async Task<IActionResult> Metrics(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetOperationalMetricsQuery(), cancellationToken), Ok);

    /// <summary>Avisos e erros recentes da API, de todas as lojas, com filtros e paginação.</summary>
    [HttpGet("logs")]
    public async Task<IActionResult> Logs([FromQuery] AppLogQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListAppLogsQuery(query.Page, query.Limit, query.Level, query.Context, query.Tenant, query.Q), cancellationToken), Ok);
    }
}
