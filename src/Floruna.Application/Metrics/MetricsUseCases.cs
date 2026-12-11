using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Metrics;

/// <summary>Leituras do painel de métricas (projeções SQL, sem agregado).</summary>
public interface IMetricsQueries
{
    /// <summary>Vendas aprovadas e não canceladas em <c>[since, before)</c>.</summary>
    Task<IReadOnlyList<SalesRow>> SalesAsync(DateTimeOffset since, DateTimeOffset? before, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, int>> OrdersByStatusAsync(CancellationToken cancellationToken);

    Task<MovementsSummary> MovementsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    Task<InventorySummary> InventoryAsync(CancellationToken cancellationToken);

    Task<ExpiringSummary> ExpiringUntilAsync(DateTimeOffset horizon, CancellationToken cancellationToken);

    /// <summary>Contadores do funil a partir do dia local (inclusive), por evento.</summary>
    Task<IReadOnlyDictionary<string, long>> FunnelCountsAsync(string sinceDate, CancellationToken cancellationToken);

    /// <summary>Pedidos não cancelados (qualquer pagamento) desde o instante: estágio final do funil e GMV.</summary>
    Task<(long Orders, long Gmv)> PlacedOrdersAsync(DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Incremento atômico (upsert) do contador do dia/evento.</summary>
    Task IncrementFunnelAsync(string date, string evt, CancellationToken cancellationToken);
}

public sealed record GetMetricsOverviewQuery(int Days) : IQuery<MetricsOverview>;

public sealed record GetRevenueChartQuery(int Days) : IQuery<RevenueChartResponse>;

public sealed record GetFunnelQuery(int Days) : IQuery<FunnelSummary>;

public sealed record TrackFunnelCommand(string? Event) : ICommand;

internal sealed class TrackFunnelValidator : AbstractValidator<TrackFunnelCommand>
{
    public TrackFunnelValidator() =>
        RuleFor(x => x.Event).Must(e => e is not null && MetricsModel.FunnelEvents.Contains(e))
            .WithMessage("event deve ser um de: view_product, add_to_cart, begin_checkout");
}

internal sealed class MetricsHandlers(IMetricsQueries queries, ITenantContext tenantContext, TimeProvider clock)
    : IQueryHandler<GetMetricsOverviewQuery, MetricsOverview>,
      IQueryHandler<GetRevenueChartQuery, RevenueChartResponse>,
      IQueryHandler<GetFunnelQuery, FunnelSummary>,
      ICommandHandler<TrackFunnelCommand>
{
    private TimeZoneInfo Zone => tenantContext.Tenant?.TimeZoneInfo ?? TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public async Task<Result<MetricsOverview>> Handle(GetMetricsOverviewQuery request, CancellationToken cancellationToken)
    {
        var days = Math.Clamp(request.Days, 1, 365);
        var now = clock.GetUtcNow();
        var since = now.AddDays(-days);
        var previousSince = since.AddDays(-days);

        // Uma consulta de vendas cobre o período atual e o anterior; separamos em memória.
        var rows = await queries.SalesAsync(previousSince, null, cancellationToken);
        var current = rows.Where(r => r.CreatedAt >= since).ToList();
        var previous = rows.Where(r => r.CreatedAt < since).ToList();

        var byStatus = await queries.OrdersByStatusAsync(cancellationToken);
        var movements = await queries.MovementsSinceAsync(since, cancellationToken);
        var inventory = await queries.InventoryAsync(cancellationToken);
        var expiring = await queries.ExpiringUntilAsync(now.AddDays(7), cancellationToken);

        return new MetricsOverview(
            new MetricsPeriod(days, CatalogMapping.Iso(since)),
            MetricsModel.Summarize(MetricsModel.Aggregate(current), MetricsModel.Aggregate(previous)),
            MetricsModel.BreakdownBy(current, r => r.Origin),
            MetricsModel.BreakdownBy(current, r => r.PaymentMethod),
            MetricsModel.TopProducts(current),
            movements, inventory, expiring, byStatus);
    }

    public async Task<Result<RevenueChartResponse>> Handle(GetRevenueChartQuery request, CancellationToken cancellationToken)
    {
        var days = Math.Clamp(request.Days, 1, 90);
        var zone = Zone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var from = today.AddDays(-(days - 1));
        var startUtc = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(from.ToDateTime(TimeOnly.MinValue))).ToUniversalTime();
        var rows = await queries.SalesAsync(startUtc, null, cancellationToken);
        return new RevenueChartResponse(MetricsModel.FillDailyRevenue(rows, from, today, zone));
    }

    public async Task<Result<FunnelSummary>> Handle(GetFunnelQuery request, CancellationToken cancellationToken)
    {
        var days = Math.Clamp(request.Days, 1, 90);
        var since = clock.GetUtcNow().AddDays(-(days - 1));
        var counts = await queries.FunnelCountsAsync(MetricsModel.StoreDate(since, Zone), cancellationToken);
        var (orders, gmv) = await queries.PlacedOrdersAsync(since, cancellationToken);
        return MetricsModel.Funnel(days, counts, orders, gmv);
    }

    public async Task<Result> Handle(TrackFunnelCommand request, CancellationToken cancellationToken)
    {
        await queries.IncrementFunnelAsync(MetricsModel.StoreDate(clock.GetUtcNow(), Zone), request.Event!, cancellationToken);
        return Result.Success();
    }
}
