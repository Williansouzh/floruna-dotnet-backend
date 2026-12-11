using Floruna.Domain.Fulfillments;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Fulfillments;

public sealed class FulfillmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TenantId Tenant = TenantId.New();

    private static Fulfillment New(string method = FulfillmentMethods.Delivery, string? date = "2030-05-12") =>
        Fulfillment.CreateForOrder(Tenant, Guid.NewGuid(), method, [new FulfillmentLine("p1", "Buquê", 2)], new FulfillmentPromise(date, "manha", "Centro", 1_500), Now);

    private static FulfillmentCommand Move(string target, string key = "chave-0001", string? expected = null, string? reason = null, string? courier = null) =>
        new(target, expected, key, reason, courier, "TRK-1", "user", Guid.NewGuid().ToString(), "master");

    private static Fulfillment InState(string state, string method = FulfillmentMethods.Delivery)
    {
        var f = New(method);
        if (state != FulfillmentStates.Unassigned)
        {
            f.Transition(Move(FulfillmentStates.Scheduled, "k-sched-1"), null, Now).IsSuccess.ShouldBeTrue();
        }

        if (state is FulfillmentStates.OutForDelivery)
        {
            f.Transition(Move(FulfillmentStates.OutForDelivery, "k-out-001"), null, Now).IsSuccess.ShouldBeTrue();
        }

        return f;
    }

    [Fact]
    public void A_new_execution_is_unassigned_at_version_zero_with_the_promise_date_as_schedule()
    {
        var f = New();

        f.State.ShouldBe(FulfillmentStates.Unassigned);
        f.Version.ShouldBe(0);
        f.ScheduledFor.ShouldBe(new DateTimeOffset(2030, 5, 12, 0, 0, 0, TimeSpan.Zero));
        f.Promise!.Fee.ShouldBe(1_500);
        f.DomainEvents.OfType<FulfillmentEvent>().ShouldHaveSingleItem().Type.ShouldBe("fulfillment.created");
        New(date: null).ScheduledFor.ShouldBeNull();
    }

    [Fact]
    public void Dispatching_opens_a_delivery_task_and_delivering_closes_it_with_an_attempt()
    {
        var f = InState(FulfillmentStates.Scheduled);

        var dispatched = f.Transition(Move(FulfillmentStates.OutForDelivery, "k-out-001", courier: "Zé"), null, Now.AddHours(1));
        dispatched.IsSuccess.ShouldBeTrue();
        f.DispatchedAt.ShouldBe(Now.AddHours(1));
        var task = dispatched.Value.NewTask!;
        task.IsOpen.ShouldBeTrue();
        task.Courier.ShouldBe("Zé");
        task.TrackingCode.ShouldBe("TRK-1");

        var delivered = f.Transition(Move(FulfillmentStates.Delivered, "k-del-001"), task, Now.AddHours(2));
        delivered.IsSuccess.ShouldBeTrue();
        f.DeliveredAt.ShouldBe(Now.AddHours(2));
        delivered.Value.ClosedTask!.State.ShouldBe(DeliveryTaskStates.Delivered);
        task.Attempts.ShouldBe(1);
        task.LastAttemptAt.ShouldBe(Now.AddHours(2));
        f.Version.ShouldBe(3);
        f.DomainEvents.OfType<FulfillmentEvent>().Select(e => e.Type).ShouldBe(["fulfillment.created", "fulfillment.scheduled", "fulfillment.dispatched", "fulfillment.delivered"]);
    }

    [Fact]
    public void A_failure_keeps_a_truncated_reason_and_can_be_rescheduled()
    {
        var f = InState(FulfillmentStates.OutForDelivery);
        var open = f.Transition(Move(FulfillmentStates.Failed, "k-fail-01", reason: new string('x', 500)), null, Now);
        open.IsSuccess.ShouldBeTrue();
        f.FailureReason.Length.ShouldBe(300);

        f.Transition(Move(FulfillmentStates.Scheduled, "k-resched"), null, Now).IsSuccess.ShouldBeTrue();
        f.State.ShouldBe(FulfillmentStates.Scheduled);
    }

    [Fact]
    public void Failing_the_task_records_the_reason_on_it()
    {
        var f = InState(FulfillmentStates.Scheduled);
        var task = f.Transition(Move(FulfillmentStates.OutForDelivery, "k-out-001"), null, Now).Value.NewTask!;

        var failed = f.Transition(Move(FulfillmentStates.Failed, "k-fail-01", reason: "ninguém em casa"), task, Now);

        failed.Value.ClosedTask!.State.ShouldBe(DeliveryTaskStates.Failed);
        task.FailureReason.ShouldBe("ninguém em casa");
    }

    [Fact]
    public void Pickup_never_goes_out_for_delivery()
    {
        var f = InState(FulfillmentStates.Scheduled, FulfillmentMethods.Pickup);

        var result = f.Transition(Move(FulfillmentStates.OutForDelivery), null, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Conflict);
        f.State.ShouldBe(FulfillmentStates.Scheduled);
        f.Version.ShouldBe(1);
    }

    [Theory]
    [InlineData(FulfillmentStates.Unassigned, FulfillmentStates.OutForDelivery)]
    [InlineData(FulfillmentStates.Unassigned, FulfillmentStates.Delivered)]
    [InlineData(FulfillmentStates.Unassigned, FulfillmentStates.Unassigned)]
    [InlineData(FulfillmentStates.Scheduled, FulfillmentStates.Unassigned)]
    public void Transitions_outside_the_table_are_refused_without_changing_anything(string from, string to)
    {
        var f = InState(from);
        var version = f.Version;

        var result = f.Transition(Move(to, "k-refused1"), null, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Message.ShouldBe($"Não é possível ir de \"{from}\" para \"{to}\".");
        f.State.ShouldBe(from);
        f.Version.ShouldBe(version);
    }

    [Fact]
    public void An_expected_state_replaces_the_default_sources()
    {
        var f = InState(FulfillmentStates.Scheduled);

        f.Transition(Move(FulfillmentStates.Cancelled, "k-exp-0001", expected: FulfillmentStates.OutForDelivery), null, Now).IsFailure.ShouldBeTrue();
        f.Transition(Move(FulfillmentStates.Cancelled, "k-exp-0002", expected: FulfillmentStates.Scheduled), null, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Order_status_and_execution_state_map_both_ways()
    {
        FulfillmentStates.FromOrderStatus("em_preparo").ShouldBe(FulfillmentStates.Scheduled);
        FulfillmentStates.FromOrderStatus("cancelado").ShouldBe(FulfillmentStates.Cancelled);
        FulfillmentStates.FromOrderStatus("pendente").ShouldBeNull();
        FulfillmentStates.ToOrderStatus(FulfillmentStates.OutForDelivery).ShouldBe("em_entrega");
        FulfillmentStates.ToOrderStatus(FulfillmentStates.Delivered).ShouldBe("entregue");
        FulfillmentStates.ToOrderStatus(FulfillmentStates.Failed).ShouldBeNull();
    }
}
