using Floruna.Application.Analytics;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record RebuildAnalyticsRequest(int? Days);

/// <summary>Números operacionais agregados por dia. Nenhuma rota devolve pedido, cliente ou contato.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/analytics")]
[Authorize(Roles = Roles.Admins)]
public sealed class AnalyticsController(ISender sender) : ApiController
{
    /// <summary>Métricas disponíveis, contadores e dimensão.</summary>
    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetAnalyticsCatalogQuery(), cancellationToken), Ok);

    /// <summary>Série diária de uma métrica operacional (1–90 dias); as taxas são calculadas na leitura.</summary>
    [HttpGet("operational")]
    public async Task<IActionResult> Operational([FromQuery] string? metric, [FromQuery] int? days, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetOperationalSeriesQuery(metric, days ?? 30), cancellationToken), Ok);

    /// <summary>Reconstrói os últimos N dias (padrão 7). Aqui as séries são lidas dos fatos, então é idempotente e barato.</summary>
    [HttpPost("rebuild")]
    public async Task<IActionResult> Rebuild(RebuildAnalyticsRequest? body, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RebuildAnalyticsCommand(body?.Days), cancellationToken), Ok);
}
