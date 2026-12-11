using Floruna.Domain.Catalog;
using Floruna.Domain.Delivery;
using Floruna.Domain.Ordering;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Commerce;

public sealed class BouquetApprovalTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly BouquetApprovalPolicy Ship = new(true, 10, "ship");
    private static readonly BouquetApprovalPolicy Hold = new(true, 10, "hold");

    private static Order Confirmed()
    {
        var (order, _) = Order.Place(OrderId.New(), new OrderPlacement(
            TenantId.New(), "k1", new CustomerContact("Ana", "11999990000", "ana@x.com.br"), null,
            [new OrderItem(ProductId.New(), null, null, "Buquê", null, 10_000, 4_000, 1)],
            new OrderTotals(10_000, 0, 0, 0), DeliveryMethod.Retirada, null, null, null, null, null, null, null, null, SubstitutionMode.AskMe), Now).Value;
        order.ChangeStatus(OrderStatus.Confirmado, null, "admin", null, null, null, Now).IsSuccess.ShouldBeTrue();
        return order;
    }

    [Fact]
    public void Sending_a_photo_opens_a_round_with_the_policy_window_and_replaces_the_previous_one()
    {
        var order = Confirmed();

        var first = order.SendBouquetPreview("/uploads/a.webp", "  fita de cetim  ", Hold, "loja@x.com", Now).Value;
        first.State.ShouldBe(BouquetPreviewState.Awaiting);
        first.ExpiresAt.ShouldBe(Now.AddMinutes(10));
        first.OnTimeout.ShouldBe("hold");
        first.StoreNote.ShouldBe("fita de cetim");

        var second = order.SendBouquetPreview("https://cdn/x.webp", null, Ship, "loja@x.com", Now.AddMinutes(1)).Value;

        first.State.ShouldBe(BouquetPreviewState.Replaced);
        first.DecidedBy.ShouldBe("system");
        order.CurrentBouquetPreview.ShouldBe(second);
        order.BouquetPreviews.Count.ShouldBe(2);
    }

    [Fact]
    public void Only_online_confirmed_or_in_preparation_orders_can_have_a_preview()
    {
        var pending = Order.Place(OrderId.New(), new OrderPlacement(
            TenantId.New(), null, new CustomerContact("Ana", "11999990000", null), null,
            [new OrderItem(ProductId.New(), null, null, "Buquê", null, 10_000, 0, 1)],
            new OrderTotals(10_000, 0, 0, 0), DeliveryMethod.Retirada, null, null, null, null, null, null, null, null, SubstitutionMode.AskMe), Now).Value.Order;

        pending.SendBouquetPreview("/u/a.webp", null, Ship, "x", Now).Error.ShouldBe(BouquetApprovalErrors.NotPreviewable);
        pending.ReleaseBouquet("x", Now).Error.ShouldBe(BouquetApprovalErrors.NotPreviewable);
    }

    [Fact]
    public void The_customer_approves_or_asks_for_changes_but_must_say_what_to_change()
    {
        var order = Confirmed();
        order.DecideBouquetPreview(true, null, Now, out _).Error.ShouldBe(BouquetApprovalErrors.NothingToApprove);
        order.SendBouquetPreview("/u/a.webp", null, Ship, "x", Now);

        order.DecideBouquetPreview(false, " ok ", Now.AddMinutes(1), out _).Error.ShouldBe(BouquetApprovalErrors.CommentRequired);
        order.CurrentBouquetPreview!.State.ShouldBe(BouquetPreviewState.Awaiting);

        order.DecideBouquetPreview(false, "Quero mais verde", Now.AddMinutes(1), out _).IsSuccess.ShouldBeTrue();
        order.CurrentBouquetPreview.State.ShouldBe(BouquetPreviewState.ChangesRequested);
        order.CurrentBouquetPreview.CustomerComment.ShouldBe("Quero mais verde");
        order.CurrentBouquetPreview.DecidedBy.ShouldBe("customer");
        order.DecideBouquetPreview(true, null, Now.AddMinutes(2), out _).Error.ShouldBe(BouquetApprovalErrors.AlreadyAnswered);
    }

    [Fact]
    public void A_late_answer_records_the_expiry_and_fails()
    {
        var order = Confirmed();
        order.SendBouquetPreview("/u/a.webp", null, Ship, "x", Now);

        var result = order.DecideBouquetPreview(true, null, Now.AddMinutes(11), out var expiredNow);

        result.Error.ShouldBe(BouquetApprovalErrors.Expired);
        expiredNow.ShouldBeTrue();
        order.CurrentBouquetPreview!.State.ShouldBe(BouquetPreviewState.Expired);
        order.ExpireBouquetPreview(Now.AddMinutes(12)).ShouldBeFalse(); // já gravada
    }

    [Fact]
    public void Release_without_any_photo_opens_a_round_without_image_and_a_second_release_conflicts()
    {
        var order = Confirmed();

        var released = order.ReleaseBouquet("gerente@x.com", Now).Value;

        released.State.ShouldBe(BouquetPreviewState.Released);
        released.PhotoUrl.ShouldBeEmpty();
        released.DecidedBy.ShouldBe("gerente@x.com");
        order.ReleaseBouquet("gerente@x.com", Now).Error.ShouldBe(BouquetApprovalErrors.AlreadyReleased);
    }

    [Fact]
    public void Release_lifts_a_round_that_was_waiting_or_changes_were_requested()
    {
        var order = Confirmed();
        order.SendBouquetPreview("/u/a.webp", null, Hold, "x", Now);
        order.ReleaseBouquet("g@x.com", Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        var again = Confirmed();
        again.SendBouquetPreview("/u/a.webp", null, Hold, "x", Now);
        again.DecideBouquetPreview(false, "mais flores", Now, out _);
        again.ReleaseBouquet("g@x.com", Now).IsSuccess.ShouldBeTrue();
        again.CurrentBouquetPreview!.State.ShouldBe(BouquetPreviewState.Released);

        var approved = Confirmed();
        approved.SendBouquetPreview("/u/a.webp", null, Hold, "x", Now);
        approved.DecideBouquetPreview(true, null, Now, out _);
        approved.ReleaseBouquet("g@x.com", Now).Error.ShouldBe(BouquetApprovalErrors.AlreadyReleased);
    }

    [Fact]
    public void Dispatch_is_blocked_until_the_round_clears_it()
    {
        var order = Confirmed();

        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.EmEntrega, Ship, Now)!.Message.ShouldContain("Envie a foto");
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.EmEntrega, BouquetApprovalPolicy.Disabled, Now).ShouldBeNull();
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.Cancelado, Ship, Now).ShouldBeNull(); // cancelar nunca é bloqueado

        order.SendBouquetPreview("/u/a.webp", null, Ship, "x", Now);
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.EmEntrega, Ship, Now.AddMinutes(4))!.Message.ShouldContain("até 6 min");

        order.DecideBouquetPreview(false, "mais flores", Now.AddMinutes(1), out _);
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.Entregue, Ship, Now.AddMinutes(2))!.Message.ShouldContain("pediu ajustes");

        order.SendBouquetPreview("/u/b.webp", null, Ship, "x", Now.AddMinutes(3));
        order.DecideBouquetPreview(true, null, Now.AddMinutes(4), out _);
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.EmEntrega, Ship, Now.AddMinutes(5)).ShouldBeNull();
    }

    [Theory]
    [InlineData("ship", true)]
    [InlineData("hold", false)]
    public void Silence_follows_the_store_rule_even_before_the_sweep_records_it(string onTimeout, bool clears)
    {
        var order = Confirmed();
        order.SendBouquetPreview("/u/a.webp", null, new BouquetApprovalPolicy(true, 10, onTimeout), "x", Now);
        var later = Now.AddMinutes(11);

        order.CurrentBouquetPreview!.State.ShouldBe(BouquetPreviewState.Awaiting); // a varredura ainda não gravou
        BouquetApprovalRules.DispatchBlocker(order, OrderStatus.EmEntrega, Ship, later).IsNullOrBlockedBy(clears);
    }
}

internal static class BlockerAssertions
{
    public static void IsNullOrBlockedBy(this Error? blocker, bool clears)
    {
        if (clears)
        {
            blocker.ShouldBeNull();
        }
        else
        {
            blocker.ShouldNotBeNull();
            blocker.Message.ShouldContain("libere o envio manualmente");
        }
    }
}
