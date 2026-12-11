using Floruna.Domain.Communications;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Communications;

public sealed class DeliveryLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_notification_starts_pending_with_no_attempts_and_only_a_masked_recipient()
    {
        var n = Notification.Create(TenantId.New(), "order.placed", Guid.NewGuid(), "order_received", 2, "Pedido recebido", "an***@gmail.com", "{\"status\":\"pendente\"}", "order.placed:1", Now);

        n.State.ShouldBe(DeliveryStates.Pending);
        n.Attempts.ShouldBe(0);
        n.AggregateType.ShouldBe("order");
        n.Channel.ShouldBe("email");
        n.RecipientMasked.ShouldBe("an***@gmail.com");
        n.NextAttemptAt.ShouldBe(Now);
    }

    [Fact]
    public void A_webhook_delivery_starts_pending_and_an_attempt_truncates_the_partner_response()
    {
        var w = WebhookDelivery.Create(TenantId.New(), Guid.NewGuid(), "order.placed", "evt-1", "{}", Now);
        var a = DeliveryAttempt.Record(TenantId.New(), DeliveryTargets.Webhook, w.Id, 1, AttemptOutcomes.Failed, 502, new string('x', 900), 120, Now);

        w.State.ShouldBe(DeliveryStates.Pending);
        a.Detail.Length.ShouldBe(DeliveryAttempt.MaxDetail);
        a.StatusCode.ShouldBe(502);
        DeliveryStates.All.ShouldBe(["pending", "delivered", "failed", "dead"]);
    }
}
