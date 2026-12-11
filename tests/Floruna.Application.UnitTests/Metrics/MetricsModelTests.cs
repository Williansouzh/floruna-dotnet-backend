using Floruna.Application.Metrics;
using Floruna.Domain.Catalog;
using Floruna.Domain.Ordering;

namespace Floruna.Application.UnitTests.Metrics;

public sealed class MetricsModelTests
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private static readonly ProductId ProductA = ProductId.New();

    private static OrderItem Item(ProductId id, string name, long price, long cost, int quantity) =>
        new(id, null, null, name, null, price, cost, quantity);

    private static SalesRow Row(DateTimeOffset at, long total, long refunded = 0, string origin = "online", string payment = "pix", params OrderItem[] items) =>
        new(at, origin, payment, total, 0, refunded, total, items);

    [Fact]
    public void Aggregate_subtracts_refunds_and_sums_cost_from_the_frozen_snapshot()
    {
        var rows = new[]
        {
            Row(DateTimeOffset.UnixEpoch, 10_000, 2_000, items: [Item(ProductA, "Buquê", 5_000, 2_000, 2)]),
            Row(DateTimeOffset.UnixEpoch, 5_000, items: [Item(ProductA, "Buquê", 5_000, 2_000, 1)]),
        };

        var total = MetricsModel.Aggregate(rows);

        total.Orders.ShouldBe(2);
        total.Revenue.ShouldBe(13_000);
        total.Refunds.ShouldBe(2_000);
        total.Cogs.ShouldBe(6_000);
        total.Units.ShouldBe(3);
    }

    [Fact]
    public void Summary_computes_margin_ticket_and_growth_against_the_previous_period()
    {
        var summary = MetricsModel.Summarize(new SalesAggregate(2, 20_000, 22_000, 2_000, 0, 8_000, 4), new SalesAggregate(1, 10_000, 0, 0, 0, 0, 1));

        summary.Profit.ShouldBe(12_000);
        summary.Margin.ShouldBe(0.6);
        summary.AverageTicket.ShouldBe(10_000);
        summary.ItemsPerOrder.ShouldBe(2);
        summary.RevenueChange.ShouldBe(1);
    }

    [Fact]
    public void Summary_without_previous_revenue_reports_full_growth_only_when_there_is_revenue()
    {
        MetricsModel.Summarize(new SalesAggregate(1, 100, 100, 0, 0, 0, 1), SalesAggregate.Empty).RevenueChange.ShouldBe(1);
        var empty = MetricsModel.Summarize(SalesAggregate.Empty, SalesAggregate.Empty);
        empty.RevenueChange.ShouldBe(0);
        empty.Margin.ShouldBe(0);
        empty.AverageTicket.ShouldBe(0);
    }

    [Fact]
    public void Breakdown_orders_by_revenue_and_names_the_blank_key()
    {
        var rows = new[]
        {
            Row(DateTimeOffset.UnixEpoch, 1_000, origin: "online"),
            Row(DateTimeOffset.UnixEpoch, 9_000, origin: "pdv"),
            Row(DateTimeOffset.UnixEpoch, 500, origin: ""),
        };

        var breakdown = MetricsModel.BreakdownBy(rows, r => r.Origin);

        breakdown.Keys.ShouldBe(["pdv", "online", "não informado"]);
        breakdown["pdv"].ShouldBe(new Breakdown(1, 9_000));
    }

    [Fact]
    public void Top_products_rank_by_revenue_and_cap_at_ten()
    {
        var items = Enumerable.Range(1, 12).Select(i => Item(ProductId.New(), $"P{i}", i * 100, 50, 1)).ToArray();
        var top = MetricsModel.TopProducts([Row(DateTimeOffset.UnixEpoch, 1, items: items)]);

        top.Count.ShouldBe(10);
        top[0].Name.ShouldBe("P12");
        top[0].Profit.ShouldBe(1_150);
    }

    [Fact]
    public void Daily_revenue_uses_the_store_day_and_fills_empty_days_with_zero()
    {
        // 01:00 UTC de 11/12 ainda é 10/12 em São Paulo (UTC-3).
        var late = new DateTimeOffset(2026, 12, 11, 1, 0, 0, TimeSpan.Zero);
        var rows = new[] { Row(late, 7_000), Row(late.AddHours(-1), 3_000, refunded: 1_000) };

        var chart = MetricsModel.FillDailyRevenue(rows, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 11), SaoPaulo);

        chart.Select(d => d.Date).ShouldBe(["2026-12-09", "2026-12-10", "2026-12-11"]);
        chart[0].ShouldBe(new DailyRevenue("2026-12-09", 0, 0));
        chart[1].ShouldBe(new DailyRevenue("2026-12-10", 9_000, 2));
        chart[2].Orders.ShouldBe(0);
    }

    [Fact]
    public void Funnel_has_four_stages_and_conversion_is_orders_over_product_views()
    {
        var funnel = MetricsModel.Funnel(30, new Dictionary<string, long> { ["view_product"] = 200, ["add_to_cart"] = 40 }, 10, 99_000);

        funnel.Stages.Select(s => s.Key).ShouldBe(["view_product", "add_to_cart", "begin_checkout", "purchase"]);
        funnel.Stages[2].Count.ShouldBe(0);
        funnel.Stages[3].Label.ShouldBe("Pedidos criados");
        funnel.Conversion.ShouldBe(0.05);
        funnel.Gmv.ShouldBe(99_000);
        MetricsModel.Funnel(30, new Dictionary<string, long>(), 5, 0).Conversion.ShouldBe(0);
    }
}
