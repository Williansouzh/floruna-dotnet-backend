using Floruna.Application.Loyalty;

namespace Floruna.Application.UnitTests.Loyalty;

/// <summary>Os mesmos casos do <c>loyalty-policy.spec.ts</c> do Nest para rateio e pontos.</summary>
public sealed class LoyaltyEarningTests
{
    [Fact]
    public void Prorating_keeps_the_exact_total_and_never_goes_negative()
    {
        var net = LoyaltyEarning.Prorate([new EarnItem("buques", 6_667), new EarnItem("vasos", 3_333)], 1_001);

        net.Sum(i => i.AmountCents).ShouldBe(10_000 - 1_001);
        net.ShouldAllBe(i => i.AmountCents >= 0);
        LoyaltyEarning.Prorate([new EarnItem("a", 500)], 9_999).Single().AmountCents.ShouldBe(0);
        LoyaltyEarning.Prorate([], 100).ShouldBeEmpty();
    }

    [Fact]
    public void Remainder_comes_out_of_the_largest_item_first()
    {
        var net = LoyaltyEarning.Prorate([new EarnItem("a", 1), new EarnItem("b", 1), new EarnItem("c", 1)], 2);

        net.Sum(i => i.AmountCents).ShouldBe(1);
    }

    [Fact]
    public void Points_floor_and_percent_rounds_half_up()
    {
        LoyaltyEarning.Points(12_399, 1).ShouldBe(123);
        LoyaltyEarning.Points(10_000, 2, multiplier: 2).ShouldBe(400);
        LoyaltyEarning.Points(10_000, -1).ShouldBe(0);
        LoyaltyEarning.Percent(250, 5).ShouldBe(13); // 12,5 → 13 (Math.round do Nest)
        LoyaltyEarning.Percent(10_000, 150).ShouldBe(10_000); // teto de 100%
    }
}
