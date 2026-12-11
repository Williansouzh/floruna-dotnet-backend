using Floruna.Domain.Commercial;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Commercial;

public sealed class CommercialTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static FlowerSubscriptionPlan Plan(bool active = true) =>
        FlowerSubscriptionPlan.Create(TenantId.New(), "Clube", string.Empty, 12_000, "monthly", [], active, Now).Value;

    [Fact]
    public void Only_the_first_activation_starts_the_recurrence()
    {
        var subscription = FlowerSubscription.Subscribe(TenantId.New(), Plan(), "Ana", "Ana@X.com", "11", string.Empty, Now).Value;
        subscription.CustomerEmail.ShouldBe("ana@x.com");
        subscription.PriceCents.ShouldBe(12_000);

        subscription.SetStatus("active", Now).Value.ShouldBeTrue();
        subscription.NextDeliveryAt.ShouldBe(Now);
        subscription.SetStatus("paused", Now.AddDays(1)).Value.ShouldBeFalse();
        subscription.PausedAt.ShouldNotBeNull();
        subscription.SetStatus("active", Now.AddDays(2)).Value.ShouldBeFalse();
        subscription.PausedAt.ShouldBeNull();
        subscription.StartedAt.ShouldBe(Now);
        subscription.SetStatus("pending", Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Inactive_plan_or_invalid_frequency_is_refused()
    {
        FlowerSubscription.Subscribe(TenantId.New(), Plan(active: false), "Ana", "a@x.com", "11", string.Empty, Now).IsFailure.ShouldBeTrue();
        FlowerSubscriptionPlan.Create(TenantId.New(), "X", string.Empty, 100, "daily", [], true, Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Proposal_total_is_items_minus_discount()
    {
        var proposal = EventProposal.Create(TenantId.New(), new EventProposalData(
            "Casamento", "Ana", "a@x.com", string.Empty, Now, string.Empty, [new ProposalItem("Mesa", 10, 15_000, 6_000), new ProposalItem("Buquê", 1, 30_000, 9_000)],
            10_000, string.Empty), Now);
        proposal.Total.ShouldBe(170_000);
        proposal.SetStatus("approved", Now).IsSuccess.ShouldBeTrue();
        proposal.SetStatus("archived", Now).IsFailure.ShouldBeTrue();
    }
}
