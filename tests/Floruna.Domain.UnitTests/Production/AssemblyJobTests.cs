using Floruna.Domain.Inventory;
using Floruna.Domain.Production;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Production;

public sealed class AssemblyJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static AssemblyJob NewJob(int quantity = 2) =>
        AssemblyJob.Plan(TenantId.New(), Guid.NewGuid(), 0, "var_111111111111111111111111", "Buquê", quantity, Guid.NewGuid(), 1,
            [new AssemblyJobLine(Guid.NewGuid().ToString(), 12, "stem", 10, true, null)], "2030-05-12", Now).Value;

    [Fact]
    public void A_planned_job_starts_in_the_queue()
    {
        var job = NewJob();

        job.State.ShouldBe(AssemblyStates.Planned);
        job.Version.ShouldBe(0);
        job.DomainEvents.OfType<AssemblyJobChanged>().Single().Type.ShouldBe("assembly.planned");
    }

    [Theory]
    [InlineData(0, "x")]
    [InlineData(1, " ")]
    public void A_job_needs_quantity_and_product(int quantity, string name)
    {
        AssemblyJob.Plan(TenantId.New(), Guid.NewGuid(), 0, null, name, quantity, Guid.NewGuid(), 1, [], null, Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void The_happy_path_walks_the_queue_and_stamps_each_step()
    {
        var job = NewJob();

        job.MoveTo(AssemblyStates.Allocated, "", Now).IsSuccess.ShouldBeTrue();
        job.MoveTo(AssemblyStates.Assembling, "", Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        job.MoveTo(AssemblyStates.Ready, "", Now.AddMinutes(2)).IsSuccess.ShouldBeTrue();

        job.State.ShouldBe(AssemblyStates.Ready);
        job.Version.ShouldBe(3);
        job.AllocatedAt.ShouldBe(Now);
        job.StartedAt.ShouldBe(Now.AddMinutes(1));
        job.ReadyAt.ShouldBe(Now.AddMinutes(2));
    }

    [Theory]
    [InlineData(AssemblyStates.Ready)]
    [InlineData(AssemblyStates.Assembling)]
    public void Steps_cannot_be_skipped(string target)
    {
        var job = NewJob();

        job.MoveTo(target, "", Now).Error.ShouldBe(ProductionErrors.InvalidTransition(AssemblyStates.Planned, target));
        job.State.ShouldBe(AssemblyStates.Planned);
    }

    [Fact]
    public void Repeating_the_current_state_changes_nothing()
    {
        var job = NewJob();
        job.MoveTo(AssemblyStates.Allocated, "", Now);

        job.MoveTo(AssemblyStates.Allocated, "", Now).IsSuccess.ShouldBeTrue();

        job.Version.ShouldBe(1);
    }

    [Fact]
    public void Blocking_keeps_the_reason_and_unblocking_clears_it()
    {
        var job = NewJob();

        job.MoveTo(AssemblyStates.Blocked, new string('x', 400), Now);
        job.BlockedReason.Length.ShouldBe(300);

        job.MoveTo(AssemblyStates.Allocated, "", Now);
        job.BlockedReason.ShouldBeEmpty();
    }

    [Fact]
    public void A_ready_or_cancelled_job_is_final()
    {
        var job = NewJob();
        job.MoveTo(AssemblyStates.Cancelled, "", Now);

        job.MoveTo(AssemblyStates.Allocated, "", Now).IsFailure.ShouldBeTrue();
        job.MoveTo(AssemblyStates.Blocked, "", Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Releasing_an_allocation_only_affects_held_ones()
    {
        var held = new MaterialAllocation(TenantId.New(), Guid.NewGuid(), Guid.NewGuid(), 13.2m, held: true, "k", Now);
        held.ReservedQuantity.ShouldBe(14); // reserva arredonda para cima

        held.MarkConsumed(Now);
        held.Release(Now);

        held.State.ShouldBe(AllocationStates.Consumed);
    }

    [Fact]
    public void A_missing_allocation_reserves_nothing_until_it_is_held_again()
    {
        var missing = new MaterialAllocation(TenantId.New(), Guid.NewGuid(), Guid.NewGuid(), 5m, held: false, "k", Now);
        missing.State.ShouldBe(AllocationStates.Released);
        missing.ReservedQuantity.ShouldBe(0);

        missing.Hold(Now);

        missing.IsHeld.ShouldBeTrue();
        missing.ReservedQuantity.ShouldBe(5);
    }

    [Fact]
    public void Material_lots_are_withdrawn_by_fefo_and_the_cost_follows_the_lots()
    {
        var tenant = TenantId.New();
        var item = Guid.NewGuid();
        var late = InventoryLot.Receive(tenant, item, 10, Now.AddDays(10), 200, Now).Value;
        var soon = InventoryLot.Receive(tenant, item, 3, Now.AddDays(2), 100, Now).Value;

        var plan = FefoAllocator.Plan([late, soon], 5, WithdrawalPurpose.Sale, Now);
        InventoryLot.Apply([late, soon], plan);

        plan.IsSatisfied.ShouldBeTrue();
        soon.Remaining.ShouldBe(0);
        late.Remaining.ShouldBe(8);
        plan.Allocations.Sum(a => (a.UnitCostCents ?? 0) * a.Quantity).ShouldBe(3 * 100 + 2 * 200);
    }
}
