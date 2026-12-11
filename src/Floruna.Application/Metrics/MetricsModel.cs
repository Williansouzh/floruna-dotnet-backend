using System.Globalization;
using Floruna.Domain.Ordering;

namespace Floruna.Application.Metrics;

// Contrato do Nest (metrics-model.ts). Os campos de dinheiro mantêm os nomes do contrato
// (revenue, cogs...) mas são SEMPRE centavos inteiros.

/// <summary>Uma venda aprovada (e não cancelada) já reduzida ao que o painel precisa.</summary>
public sealed record SalesRow(
    DateTimeOffset CreatedAt, string Origin, string PaymentMethod, long SubtotalCents, long DiscountCents,
    long RefundedCents, long TotalCents, IReadOnlyList<OrderItem> Items);

public sealed record SalesAggregate(long Orders, long Revenue, long GrossRevenue, long Discounts, long Refunds, long Cogs, long Units)
{
    public static SalesAggregate Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

public sealed record SalesSummary(
    long Orders, long Revenue, long GrossRevenue, long Discounts, long Refunds, long Cogs, long Profit, double Margin,
    long AverageTicket, double ItemsPerOrder, long PreviousRevenue, double RevenueChange);

public sealed record Breakdown(long Orders, long Revenue);

public sealed record TopProduct(string ProductId, string Name, long Units, long Revenue, long Profit);

public sealed record MovementsSummary(long Entrada, long Venda, long Perda, long Ajuste);

public sealed record InventorySummary(long Products, long Units, long ValuationCost, long ValuationRetail, long LowStock, long OutOfStock);

public sealed record ExpiringSummary(long Lots, long Units);

public sealed record MetricsPeriod(int Days, string Since);

public sealed record MetricsOverview(
    MetricsPeriod Period, SalesSummary Sales, IReadOnlyDictionary<string, Breakdown> SalesByOrigin,
    IReadOnlyDictionary<string, Breakdown> SalesByPayment, IReadOnlyList<TopProduct> TopProducts, MovementsSummary Movements,
    InventorySummary Inventory, ExpiringSummary Expiring, IReadOnlyDictionary<string, int> OrdersByStatus);

public sealed record DailyRevenue(string Date, long Revenue, long Orders);

/// <summary>Resposta de <c>GET /metrics/revenue-chart</c>: o Nest devolve <c>{ data: [...] }</c> dentro do envelope.</summary>
public sealed record RevenueChartResponse(IReadOnlyList<DailyRevenue> Data);

public sealed record FunnelStage(string Key, string Label, long Count);

public sealed record FunnelSummary(int Days, IReadOnlyList<FunnelStage> Stages, double Conversion, long Gmv);

/// <summary>Funções puras do painel: testáveis sem banco.</summary>
public static class MetricsModel
{
    public static readonly IReadOnlyList<string> FunnelEvents = ["view_product", "add_to_cart", "begin_checkout"];

    public static SalesAggregate Aggregate(IEnumerable<SalesRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        long orders = 0, revenue = 0, gross = 0, discounts = 0, refunds = 0, cogs = 0, units = 0;
        foreach (var row in rows)
        {
            orders++;
            gross += row.SubtotalCents;
            discounts += row.DiscountCents;
            refunds += row.RefundedCents;
            revenue += row.TotalCents - row.RefundedCents;
            foreach (var item in row.Items)
            {
                units += item.Quantity;
                cogs += item.UnitCostCents * item.Quantity;
            }
        }

        return new SalesAggregate(orders, revenue, gross, discounts, refunds, cogs, units);
    }

    public static SalesSummary Summarize(SalesAggregate current, SalesAggregate previous)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(previous);
        var profit = current.Revenue - current.Cogs;
        var change = previous.Revenue > 0
            ? (double)(current.Revenue - previous.Revenue) / previous.Revenue
            : current.Revenue > 0 ? 1 : 0;
        return new SalesSummary(
            current.Orders, current.Revenue, current.GrossRevenue, current.Discounts, current.Refunds, current.Cogs, profit,
            current.Revenue > 0 ? (double)profit / current.Revenue : 0,
            current.Orders > 0 ? (long)Math.Round((double)current.Revenue / current.Orders, MidpointRounding.AwayFromZero) : 0,
            current.Orders > 0 ? (double)current.Units / current.Orders : 0,
            previous.Revenue, change);
    }

    /// <summary>Quebra por origem/pagamento, ordenada por receita decrescente. Vazio vira <c>não informado</c>.</summary>
    public static IReadOnlyDictionary<string, Breakdown> BreakdownBy(IEnumerable<SalesRow> rows, Func<SalesRow, string> key)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(key);
        var result = new Dictionary<string, Breakdown>(StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(r => string.IsNullOrEmpty(key(r)) ? "não informado" : key(r), StringComparer.Ordinal)
                     .Select(g => (g.Key, Breakdown: new Breakdown(g.Count(), g.Sum(r => r.TotalCents - r.RefundedCents))))
                     .OrderByDescending(x => x.Breakdown.Revenue))
        {
            result[group.Key] = group.Breakdown;
        }

        return result;
    }

    /// <summary>Top 10 por receita (preço × quantidade, sem descontar cupom — como no Nest).</summary>
    public static IReadOnlyList<TopProduct> TopProducts(IEnumerable<SalesRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return [.. rows.SelectMany(r => r.Items)
            .GroupBy(i => i.ProductId.ToString(), StringComparer.Ordinal)
            .Select(g =>
            {
                var revenue = g.Sum(i => i.UnitPriceCents * i.Quantity);
                var cost = g.Sum(i => i.UnitCostCents * i.Quantity);
                return new TopProduct(g.Key, g.First().Name, g.Sum(i => (long)i.Quantity), revenue, revenue - cost);
            })
            .OrderByDescending(p => p.Revenue)
            .Take(10)];
    }

    /// <summary>Um item por dia local da loja, do primeiro ao último, preenchendo com zero os dias sem venda.</summary>
    public static IReadOnlyList<DailyRevenue> FillDailyRevenue(IEnumerable<SalesRow> rows, DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(zone);
        var byDate = rows
            .GroupBy(r => StoreDate(r.CreatedAt, zone))
            .ToDictionary(g => g.Key, g => (Revenue: g.Sum(r => r.TotalCents - r.RefundedCents), Orders: g.LongCount()));
        var result = new List<DailyRevenue>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            result.Add(byDate.TryGetValue(key, out var v) ? new DailyRevenue(key, v.Revenue, v.Orders) : new DailyRevenue(key, 0, 0));
        }

        return result;
    }

    /// <summary>Dia local da loja em <c>yyyy-MM-dd</c> — o dia em que a florista trabalhou, não o UTC.</summary>
    public static string StoreDate(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static string StageLabel(string key) => key switch
    {
        "view_product" => "Visitas a produto",
        "add_to_cart" => "Adições ao carrinho",
        "begin_checkout" => "Checkouts iniciados",
        _ => "Pedidos criados",
    };

    public static FunnelSummary Funnel(int days, IReadOnlyDictionary<string, long> counts, long purchases, long gmv)
    {
        ArgumentNullException.ThrowIfNull(counts);
        long Count(string key) => counts.TryGetValue(key, out var v) ? v : 0;
        var views = Count("view_product");
        string[] keys = ["view_product", "add_to_cart", "begin_checkout"];
        List<FunnelStage> stages = [.. keys.Select(k => new FunnelStage(k, StageLabel(k), Count(k))), new FunnelStage("purchase", StageLabel("purchase"), purchases)];
        return new FunnelSummary(days, stages, views > 0 ? (double)purchases / views : 0, gmv);
    }
}
