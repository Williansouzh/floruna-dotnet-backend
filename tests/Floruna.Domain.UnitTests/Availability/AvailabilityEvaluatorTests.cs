using Floruna.Domain.Availability;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Availability;

public sealed class AvailabilityEvaluatorTests
{
    private static readonly Guid Rose = Guid.NewGuid();
    private static readonly Guid Ribbon = Guid.NewGuid();

    private static MaterialRequirement Need(Guid item, decimal perUnit, bool required = true, string? group = null) => new(item, perUnit, required, group);

    private static MaterialSupply Have(Guid item, decimal available, decimal? usable = null) => new(item, available, usable ?? available);

    [Fact]
    public void Without_requirements_nothing_can_be_promised()
    {
        var result = AvailabilityEvaluator.Evaluate([], [], 1);

        result.Available.ShouldBeFalse();
        result.MaxQuantity.ShouldBe(0);
        result.Reasons.ShouldBe([AvailabilityReasons.NoRequirements]);
    }

    [Fact]
    public void Enough_material_is_available_and_the_max_rounds_down()
    {
        var result = AvailabilityEvaluator.Evaluate([Need(Rose, 12.6m)], [Have(Rose, 40)], 3);

        result.Available.ShouldBeTrue();
        result.MaxQuantity.ShouldBe(3); // 40 / 12,6 = 3,17: meio buquê não conta
        result.Reasons.ShouldBe([AvailabilityReasons.Available]);
        result.Shortages.ShouldBeEmpty();
    }

    [Fact]
    public void The_scarcest_required_material_bounds_the_quantity_and_optional_lines_are_ignored()
    {
        var result = AvailabilityEvaluator.Evaluate(
            [Need(Rose, 10), Need(Ribbon, 2), Need(Guid.NewGuid(), 1, required: false)], [Have(Rose, 100), Have(Ribbon, 7)], 4);

        result.Available.ShouldBeFalse();
        result.MaxQuantity.ShouldBe(3);
        result.Reasons.ShouldBe([AvailabilityReasons.InsufficientMaterial]);
        var shortage = result.Shortages.ShouldHaveSingleItem();
        shortage.InventoryItemId.ShouldBe(Ribbon.ToString());
        shortage.Needed.ShouldBe(8);
        shortage.Have.ShouldBe(7);
    }

    [Fact]
    public void A_material_without_stock_is_missing_and_one_with_only_expired_lots_is_expired()
    {
        AvailabilityEvaluator.Evaluate([Need(Rose, 1)], [], 1).Reasons.ShouldBe([AvailabilityReasons.MissingMaterial]);
        AvailabilityEvaluator.Evaluate([Need(Rose, 1)], [Have(Rose, 0)], 1).Reasons.ShouldBe([AvailabilityReasons.MissingMaterial]);

        var expired = AvailabilityEvaluator.Evaluate([Need(Rose, 1)], [Have(Rose, 10, usable: 0)], 2);
        expired.Reasons.ShouldBe([AvailabilityReasons.ExpiredLots]);
        expired.MaxQuantity.ShouldBe(0);
    }

    [Fact]
    public void A_flexible_group_is_satisfied_by_the_best_single_alternative()
    {
        var tulip = Guid.NewGuid();
        var requirements = new[] { Need(Rose, 5, group: "flor"), Need(tulip, 5, group: "flor") };

        var enough = AvailabilityEvaluator.Evaluate(requirements, [Have(Rose, 4), Have(tulip, 12)], 2);
        enough.Available.ShouldBeTrue();
        enough.MaxQuantity.ShouldBe(2);

        var short_ = AvailabilityEvaluator.Evaluate(requirements, [Have(Rose, 4), Have(tulip, 8)], 2);
        short_.Available.ShouldBeFalse();
        short_.MaxQuantity.ShouldBe(1);
        short_.Shortages.ShouldHaveSingleItem().InventoryItemId.ShouldBe(Rose.ToString());
    }

    [Fact]
    public void Only_optional_lines_leave_nothing_to_promise()
    {
        var result = AvailabilityEvaluator.Evaluate([Need(Rose, 1, required: false)], [Have(Rose, 10)], 1);

        result.Available.ShouldBeFalse();
        result.MaxQuantity.ShouldBe(0);
    }

    [Fact]
    public void Only_a_refused_quote_raises_an_event_and_it_expires_in_an_hour()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var refused = AvailabilityQuote.Record(TenantId.New(), "var_1", 5, "2030-05-12", null, AvailabilityEvaluator.Evaluate([Need(Rose, 1)], [], 5), now);
        var accepted = AvailabilityQuote.Record(TenantId.New(), "var_1", 1, "2030-05-12", Guid.NewGuid(), AvailabilityEvaluator.Evaluate([Need(Rose, 1)], [Have(Rose, 3)], 1), now);

        refused.Available.ShouldBeFalse();
        refused.DomainEvents.OfType<AvailabilityQuoteFailed>().ShouldHaveSingleItem().QuoteId.ShouldBe(refused.Id);
        accepted.Available.ShouldBeTrue();
        accepted.DomainEvents.ShouldBeEmpty();
        accepted.ExpiresAt.ShouldBe(now.AddHours(1));
    }
}
