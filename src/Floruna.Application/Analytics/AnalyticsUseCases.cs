using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Metrics;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Analytics;

/// <summary>
/// Taxonomia das métricas operacionais (D-025 do Nest): contadores aditivos por dia local da loja, sem PII.
/// Taxa nenhuma é guardada: percentual e razão são calculados na leitura.
/// </summary>
public static class OperationalMetrics
{
    public static readonly IReadOnlyList<string> All = ["promise", "waste", "margin", "assembly", "delivery"];

    public static readonly IReadOnlyDictionary<string, string[]> Counters = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["promise"] = ["quoted", "accepted", "expired", "onTime", "late"],
        ["waste"] = ["records", "quantity", "costCents"],
        ["margin"] = ["orders", "revenueCents", "materialCostCents", "wasteCostCents"],
        ["assembly"] = ["planned", "allocated", "started", "ready", "blocked", "cancelled"],
        ["delivery"] = ["scheduled", "dispatched", "delivered", "failed"],
    };

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["promise"] = "Promessa de entrega",
        ["waste"] = "Perdas de material",
        ["margin"] = "Margem real",
        ["assembly"] = "Montagem",
        ["delivery"] = "Entrega",
    };

    public static readonly IReadOnlyDictionary<string, string> Dimensions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["promise"] = "Método (entrega ou retirada)",
        ["waste"] = "Causa da perda",
        ["margin"] = "Total da loja",
        ["assembly"] = "Total da loja",
        ["delivery"] = "Total da loja",
    };

    private static double? Ratio(long numerator, long denominator) =>
        denominator > 0 ? Math.Round((double)numerator / denominator, 4, MidpointRounding.AwayFromZero) : null;

    private static long Of(IReadOnlyDictionary<string, long> totals, string name) => totals.TryGetValue(name, out var v) ? v : 0;

    /// <summary>Taxas derivadas na leitura; cada uma responde a uma pergunta que a loja faz.</summary>
    public static IReadOnlyDictionary<string, double?> RatesOf(string metric, IReadOnlyDictionary<string, long> totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        switch (metric)
        {
            case "promise":
                return new Dictionary<string, double?>
                {
                    ["acceptanceRate"] = Ratio(Of(totals, "accepted"), Of(totals, "quoted")),
                    ["onTimeRate"] = Ratio(Of(totals, "onTime"), Of(totals, "onTime") + Of(totals, "late")),
                };
            case "margin":
                var revenue = Of(totals, "revenueCents");
                var cost = Of(totals, "materialCostCents") + Of(totals, "wasteCostCents");
                var orders = Of(totals, "orders");
                return new Dictionary<string, double?>
                {
                    ["grossMarginCents"] = revenue - cost,
                    ["marginRate"] = Ratio(revenue - cost, revenue),
                    ["averageTicketCents"] = orders > 0 ? Math.Round((double)revenue / orders, MidpointRounding.AwayFromZero) : null,
                };
            case "waste":
                var records = Of(totals, "records");
                return new Dictionary<string, double?>
                {
                    ["averageCostCents"] = records > 0 ? Math.Round((double)Of(totals, "costCents") / records, MidpointRounding.AwayFromZero) : null,
                };
            case "assembly":
                return new Dictionary<string, double?>
                {
                    ["blockRate"] = Ratio(Of(totals, "blocked"), Of(totals, "planned")),
                    ["completionRate"] = Ratio(Of(totals, "ready"), Of(totals, "planned")),
                };
            default:
                return new Dictionary<string, double?>
                {
                    ["failureRate"] = Ratio(Of(totals, "failed"), Of(totals, "delivered") + Of(totals, "failed")),
                };
        }
    }
}

public sealed record OperationalMetricInfo(string Metric, string Label, string Dimension, IReadOnlyList<string> Counters);

public sealed record AnalyticsCatalog(IReadOnlyList<OperationalMetricInfo> Metrics);

public sealed record OperationalSeriesPoint(string Date, string Dimension, IReadOnlyDictionary<string, long> Counters);

public sealed record OperationalSeries(
    string Metric, int Days, string From, string To, IReadOnlyDictionary<string, long> Totals,
    IReadOnlyList<OperationalSeriesPoint> Series, IReadOnlyDictionary<string, double?> Rates);

public sealed record RebuildAnalyticsResponse(int Days, int Metrics);

/// <summary>Pedido (não cancelado) reduzido ao fato que a margem soma.</summary>
public sealed record OrderFact(DateTimeOffset At, long TotalCents);

/// <summary>Perda registrada no ledger de estoque, com o custo dos lotes consumidos.</summary>
public sealed record WasteFact(DateTimeOffset At, long Quantity, long CostCents);

public interface IAnalyticsQueries
{
    Task<IReadOnlyList<OrderFact>> OrdersAsync(DateTimeOffset from, CancellationToken cancellationToken);

    Task<IReadOnlyList<WasteFact>> WasteAsync(DateTimeOffset from, CancellationToken cancellationToken);
}

public sealed record GetAnalyticsCatalogQuery : IQuery<AnalyticsCatalog>;

public sealed record GetOperationalSeriesQuery(string? Metric, int Days) : IQuery<OperationalSeries>;

public sealed record RebuildAnalyticsCommand(int? Days) : ICommand<RebuildAnalyticsResponse>;

internal sealed class RebuildAnalyticsValidator : AbstractValidator<RebuildAnalyticsCommand>
{
    public RebuildAnalyticsValidator() =>
        RuleFor(x => x.Days).InclusiveBetween(1, 90).When(x => x.Days is not null).WithMessage("days deve estar entre 1 e 90.");
}

/// <summary>
/// As séries são calculadas NA LEITURA a partir dos fatos (pedidos e ledger de estoque), em vez de uma projeção
/// incremental como a do Nest (que precisa de cursor e rebuild). Por isso "reconstruir" é, por construção, sempre verdadeiro.
/// </summary>
internal sealed class AnalyticsHandlers(IAnalyticsQueries queries, ITenantContext tenantContext, TimeProvider clock)
    : IQueryHandler<GetAnalyticsCatalogQuery, AnalyticsCatalog>,
      IQueryHandler<GetOperationalSeriesQuery, OperationalSeries>,
      ICommandHandler<RebuildAnalyticsCommand, RebuildAnalyticsResponse>
{
    public Task<Result<AnalyticsCatalog>> Handle(GetAnalyticsCatalogQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(new AnalyticsCatalog([.. OperationalMetrics.All.Select(m =>
            new OperationalMetricInfo(m, OperationalMetrics.Labels[m], OperationalMetrics.Dimensions[m], OperationalMetrics.Counters[m]))])));

    public async Task<Result<OperationalSeries>> Handle(GetOperationalSeriesQuery request, CancellationToken cancellationToken)
    {
        // Como no Nest: métrica desconhecida cai em "margin"; dias entre 1 e 90.
        var metric = request.Metric is { } m && OperationalMetrics.All.Contains(m) ? m : "margin";
        var days = Math.Clamp(request.Days, 1, 90);
        var zone = tenantContext.Tenant?.TimeZoneInfo ?? TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var now = clock.GetUtcNow();
        var to = MetricsModel.StoreDate(now, zone);
        var fromDay = DateOnly.ParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-(days - 1));
        var from = fromDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var fromInstant = new DateTimeOffset(fromDay.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(fromDay.ToDateTime(TimeOnly.MinValue))).ToUniversalTime();

        var points = metric switch
        {
            "margin" => await MarginAsync(fromInstant, zone, cancellationToken),
            "waste" => await WasteAsync(fromInstant, zone, cancellationToken),
            _ => [], // promise/assembly/delivery: o .NET ainda não tem os módulos de origem (série vazia)
        };

        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var point in points)
        {
            foreach (var (name, value) in point.Counters)
            {
                totals[name] = totals.GetValueOrDefault(name) + value;
            }
        }

        return new OperationalSeries(metric, days, from, to, totals, points, OperationalMetrics.RatesOf(metric, totals));
    }

    public Task<Result<RebuildAnalyticsResponse>> Handle(RebuildAnalyticsCommand request, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(new RebuildAnalyticsResponse(request.Days ?? 7, OperationalMetrics.All.Count)));

    private async Task<List<OperationalSeriesPoint>> MarginAsync(DateTimeOffset from, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var orders = await queries.OrdersAsync(from, cancellationToken);
        var waste = await queries.WasteAsync(from, cancellationToken);
        var byDay = new SortedDictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);

        void Add(DateTimeOffset at, string counter, long value)
        {
            if (value == 0)
            {
                return; // contador zerado não vira bucket
            }

            var day = MetricsModel.StoreDate(at, zone);
            if (!byDay.TryGetValue(day, out var counters))
            {
                byDay[day] = counters = new Dictionary<string, long>(StringComparer.Ordinal);
            }

            counters[counter] = counters.GetValueOrDefault(counter) + value;
        }

        foreach (var order in orders)
        {
            Add(order.At, "orders", 1);
            Add(order.At, "revenueCents", order.TotalCents);
        }

        foreach (var loss in waste)
        {
            Add(loss.At, "wasteCostCents", loss.CostCents);
        }

        return [.. byDay.Select(d => new OperationalSeriesPoint(d.Key, string.Empty, d.Value))];
    }

    private async Task<List<OperationalSeriesPoint>> WasteAsync(DateTimeOffset from, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var waste = await queries.WasteAsync(from, cancellationToken);
        // O ledger não guarda a causa da perda como categoria: toda perda cai em "outro".
        return [.. waste.GroupBy(w => MetricsModel.StoreDate(w.At, zone), StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new OperationalSeriesPoint(g.Key, "outro", new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["records"] = g.Count(),
                ["quantity"] = g.Sum(w => w.Quantity),
                ["costCents"] = g.Sum(w => w.CostCents),
            }.Where(kv => kv.Value != 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)))];
    }
}
