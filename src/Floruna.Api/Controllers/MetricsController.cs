using Floruna.Application.Messaging;
using Floruna.Application.Metrics;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record TrackFunnelRequest(string? Event);

/// <summary>KPIs de estoque e vendas e funil da vitrine.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/metrics")]
public sealed class MetricsController(ISender sender) : ApiController
{
    /// <summary>Visão consolidada de KPIs (período em dias, 1–365, padrão 30).</summary>
    [HttpGet]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Overview([FromQuery] int? days, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetMetricsOverviewQuery(days ?? 30), cancellationToken), Ok);

    /// <summary>Faturamento diário dos últimos N dias (1–90, padrão 30). Como no Nest, o corpo é <c>{ data: [...] }</c> dentro do envelope.</summary>
    [HttpGet("revenue-chart")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> RevenueChart([FromQuery] int? days, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetRevenueChartQuery(days ?? 30), cancellationToken), Ok);

    /// <summary>Funil de conversão da vitrine nos últimos N dias (1–90, padrão 30).</summary>
    [HttpGet("funnel")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Funnel([FromQuery] int? days, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFunnelQuery(days ?? 30), cancellationToken), Ok);

    /// <summary>Sink PÚBLICO dos eventos de funil da vitrine (agregado, sem PII).</summary>
    [HttpPost("funnel/track")]
    [AllowAnonymous]
    [EnableRateLimiting(Security.RateLimitingSetup.FunnelPolicy)]
    public async Task<IActionResult> Track(TrackFunnelRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new TrackFunnelCommand(body.Event), cancellationToken));
    }
}
