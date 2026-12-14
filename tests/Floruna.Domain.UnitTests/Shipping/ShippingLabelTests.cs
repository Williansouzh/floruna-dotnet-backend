using Floruna.Domain.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Shipping;

public sealed class ShippingLabelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static ShippingLabel Started() => ShippingLabel.Start(Floruna.SharedKernel.TenantId.New(), Guid.NewGuid(), "cart-1", "ORD-1", 1_890, Now);

    [Fact]
    public void A_new_label_starts_in_the_cart_and_walks_to_generated_clearing_the_last_error()
    {
        var label = Started();
        label.Status.ShouldBe(ShippingLabelStatuses.Carted);
        label.RecordFailure("Saldo insuficiente", Now);
        label.LastError.ShouldBe("Saldo insuficiente");

        label.MarkPurchased(Now.AddMinutes(1));
        label.Status.ShouldBe(ShippingLabelStatuses.Purchased);
        label.LastError.ShouldBeEmpty();

        label.MarkGenerated(Now.AddMinutes(2));
        label.Status.ShouldBe(ShippingLabelStatuses.Generated);
        label.CanCancel.ShouldBeTrue();
    }

    [Fact]
    public void Tracking_keeps_the_known_values_when_the_carrier_has_not_issued_new_ones_and_a_posted_label_cannot_be_cancelled()
    {
        var label = Started();
        label.MarkPurchased(Now);
        label.MarkGenerated(Now);

        label.RecordTracking("ME1BR", "released", Now);
        label.RecordTracking(string.Empty, string.Empty, Now.AddHours(1));
        label.TrackingCode.ShouldBe("ME1BR");
        label.ShipmentStatus.ShouldBe("released");
        label.CanCancel.ShouldBeTrue();

        label.RecordTracking("ME1BR", "posted", Now.AddDays(1));
        label.CanCancel.ShouldBeFalse();
    }

    [Fact]
    public void Restarting_a_cancelled_label_reuses_the_row_with_a_clean_slate()
    {
        var label = Started();
        label.MarkPurchased(Now);
        label.MarkGenerated(Now);
        label.RecordTracking("ME1BR", "released", Now);
        label.MarkCancelled(Now.AddHours(1));
        label.Status.ShouldBe(ShippingLabelStatuses.Cancelled);
        label.CanCancel.ShouldBeFalse();

        label.Restart("cart-2", "ORD-2", 2_000, Now.AddDays(1));

        label.Status.ShouldBe(ShippingLabelStatuses.Carted);
        label.MelhorEnvioOrderId.ShouldBe("cart-2");
        label.PriceCents.ShouldBe(2_000);
        label.TrackingCode.ShouldBeEmpty();
        label.ShipmentStatus.ShouldBeEmpty();
    }

    [Fact]
    public void A_long_error_is_trimmed_to_what_the_column_holds()
    {
        var label = Started();
        label.RecordFailure(new string('x', 500), Now);
        label.LastError.Length.ShouldBe(300);
    }
}
