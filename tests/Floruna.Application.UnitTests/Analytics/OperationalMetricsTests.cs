using Floruna.Application.Analytics;

namespace Floruna.Application.UnitTests.Analytics;

public sealed class OperationalMetricsTests
{
    private static Dictionary<string, long> Totals(params (string, long)[] values) => values.ToDictionary(v => v.Item1, v => v.Item2);

    [Fact]
    public void Every_metric_has_label_dimension_and_counters()
    {
        OperationalMetrics.All.ShouldBe(["promise", "waste", "margin", "assembly", "delivery"]);
        foreach (var metric in OperationalMetrics.All)
        {
            OperationalMetrics.Labels.ShouldContainKey(metric);
            OperationalMetrics.Dimensions.ShouldContainKey(metric);
            OperationalMetrics.Counters[metric].ShouldNotBeEmpty();
        }
    }

    [Fact]
    public void Margin_rates_use_revenue_minus_material_and_waste_cost()
    {
        var rates = OperationalMetrics.RatesOf("margin", Totals(("orders", 4), ("revenueCents", 40_000), ("materialCostCents", 10_000), ("wasteCostCents", 2_000)));

        rates["grossMarginCents"].ShouldBe(28_000);
        rates["marginRate"].ShouldBe(0.7);
        rates["averageTicketCents"].ShouldBe(10_000);
    }

    [Fact]
    public void Rates_are_null_when_the_denominator_is_zero()
    {
        OperationalMetrics.RatesOf("margin", Totals())["marginRate"].ShouldBeNull();
        OperationalMetrics.RatesOf("margin", Totals())["averageTicketCents"].ShouldBeNull();
        OperationalMetrics.RatesOf("promise", Totals())["acceptanceRate"].ShouldBeNull();
        OperationalMetrics.RatesOf("delivery", Totals())["failureRate"].ShouldBeNull();
        OperationalMetrics.RatesOf("waste", Totals())["averageCostCents"].ShouldBeNull();
    }

    [Fact]
    public void Ratios_round_to_four_decimals()
    {
        OperationalMetrics.RatesOf("promise", Totals(("quoted", 3), ("accepted", 1)))["acceptanceRate"].ShouldBe(0.3333);
        OperationalMetrics.RatesOf("promise", Totals(("onTime", 9), ("late", 1)))["onTimeRate"].ShouldBe(0.9);
        OperationalMetrics.RatesOf("assembly", Totals(("planned", 10), ("blocked", 1), ("ready", 8)))["completionRate"].ShouldBe(0.8);
        OperationalMetrics.RatesOf("delivery", Totals(("delivered", 9), ("failed", 1)))["failureRate"].ShouldBe(0.1);
        OperationalMetrics.RatesOf("waste", Totals(("records", 3), ("costCents", 1_000)))["averageCostCents"].ShouldBe(333);
    }
}
