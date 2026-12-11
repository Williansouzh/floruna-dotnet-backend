using Floruna.Domain.Communications;
using Floruna.Domain.Integrations;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Communications;

public sealed class WebhookDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TenantId Tenant = new(Guid.NewGuid());

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(6, 960)]
    [InlineData(20, 3600)]
    public void Backoff_doubles_from_30_seconds_up_to_one_hour(int attempts, int seconds) =>
        WebhookDelivery.BackoffOf(attempts).ShouldBe(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void A_failure_before_the_limit_schedules_the_next_attempt_and_keeps_the_status()
    {
        var delivery = WebhookDelivery.Create(Tenant, Guid.NewGuid(), "order.created", "e1", "{}", Now);

        var dead = delivery.MarkFailed(new string('x', 500), 502, Now);

        dead.ShouldBeFalse();
        delivery.State.ShouldBe(DeliveryStates.Failed);
        delivery.StatusCode.ShouldBe(502);
        delivery.LastError.Length.ShouldBe(WebhookDelivery.MaxError);
        delivery.NextAttemptAt.ShouldBe(Now + TimeSpan.FromSeconds(30));
        delivery.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Delivered_clears_the_error_and_the_lease()
    {
        var delivery = WebhookDelivery.Create(Tenant, Guid.NewGuid(), "order.created", "e1", "{}", Now);
        delivery.MarkFailed("HTTP 500", 500, Now);

        delivery.MarkDelivered(204, Now.AddMinutes(1));

        delivery.State.ShouldBe(DeliveryStates.Delivered);
        delivery.StatusCode.ShouldBe(204);
        delivery.LastError.ShouldBeEmpty();
        delivery.DeliveredAt.ShouldBe(Now.AddMinutes(1));
        delivery.LeaseUntil.ShouldBeNull();
    }

    [Fact]
    public void A_removed_subscription_sends_the_delivery_straight_to_the_dead_queue()
    {
        var delivery = WebhookDelivery.Create(Tenant, Guid.NewGuid(), "order.created", "e1", "{}", Now);

        delivery.MarkDead("Assinatura removida ou desativada.", Now);

        delivery.State.ShouldBe(DeliveryStates.Dead);
        delivery.LastError.ShouldBe("Assinatura removida ou desativada.");
    }

    [Fact]
    public void The_endpoint_turns_failing_after_three_straight_failures_and_a_success_heals_it()
    {
        var subscription = WebhookSubscription.Create(Tenant, "https://parceiro.com.br/a", Now);
        subscription.Mirror(["order.created"], active: true, "cifrado", Now);

        subscription.RecordFailure("HTTP 500", Now);
        subscription.RecordFailure("HTTP 500", Now);
        subscription.State.ShouldBe(SubscriptionStates.Healthy);
        subscription.RecordFailure(new string('y', 400), Now);
        subscription.State.ShouldBe(SubscriptionStates.Failing);
        subscription.LastDeliveryError.Length.ShouldBe(WebhookSubscription.MaxError);
        subscription.Active.ShouldBeTrue();

        subscription.RecordSuccess(Now.AddHours(1));
        subscription.State.ShouldBe(SubscriptionStates.Healthy);
        subscription.ConsecutiveFailures.ShouldBe(0);
        subscription.LastDeliveryError.ShouldBeEmpty();
        subscription.LastDeliveryAt.ShouldBe(Now.AddHours(1));
    }

    [Fact]
    public void An_inactive_endpoint_is_never_marked_failing()
    {
        var subscription = WebhookSubscription.Create(Tenant, "https://parceiro.com.br/a", Now);
        subscription.Mirror(["order.created"], active: false, "cifrado", Now);

        for (var i = 0; i < 5; i++)
        {
            subscription.RecordFailure("HTTP 500", Now);
        }

        subscription.State.ShouldBe(SubscriptionStates.Disabled);
    }
}
