using Floruna.Domain.Catalog;
using Floruna.Domain.Delivery;
using Floruna.Domain.Ordering;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Commerce;

public sealed class OrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static OrderPlacement Placement(long subtotal = 10_000, long discount = 0, long fee = 1_500, DeliveryMethod method = DeliveryMethod.Retirada) => new(
        TenantId.New(), "k1", new CustomerContact("Ana", "11999990000", "ana@x.com.br"), null,
        [new OrderItem(ProductId.New(), null, null, "Buquê", null, subtotal, 4_000, 1)],
        new OrderTotals(subtotal, discount, fee, 0), method, null, null, null, null, null, null, null, null, SubstitutionMode.AskMe);

    private static (Order Order, string Token) Placed() => Order.Place(OrderId.New(), Placement(), Now).Value;

    [Fact]
    public void Erasing_personal_data_keeps_the_financial_record_and_only_settled_orders_are_erasable()
    {
        var (order, _) = Placed();
        order.IsSettled.ShouldBeFalse();
        var total = order.TotalCents;

        order.ErasePersonalData(Now.AddDays(1));

        order.Customer.Name.ShouldBe(Order.ErasedName);
        order.Customer.Phone.ShouldBeEmpty();
        order.Customer.Email.ShouldBeNull();
        order.Address.ShouldBeNull();
        order.GiftCard.ShouldBeNull();
        order.CustomerId.ShouldBeNull();
        order.PrivacyErasedAt.ShouldBe(Now.AddDays(1));
        order.TotalCents.ShouldBe(total);
        order.Items.ShouldHaveSingleItem().Name.ShouldBe("Buquê");

        order.ChangeStatus(OrderStatus.Cancelado, null, "master", "teste", null, null, Now.AddDays(2)).IsSuccess.ShouldBeTrue();
        order.IsSettled.ShouldBeTrue();
    }

    [Fact]
    public void Erasing_personal_data_drops_the_recipient_document_but_keeps_what_was_quoted()
    {
        var shipping = new OrderShipping(ShippingProviders.MelhorEnvio, "1", "PAC", "Correios", 2_450, 8, 10, "52998224725");
        var (order, _) = Order.Place(OrderId.New(), Placement() with { Shipping = shipping, BuyerDocument = "11144477735" }, Now).Value;
        order.Shipping.ShouldBe(shipping);
        order.BuyerDocument.ShouldBe("11144477735");

        order.ErasePersonalData(Now.AddDays(1));

        order.Shipping!.RecipientDocument.ShouldBeEmpty();
        order.BuyerDocument.ShouldBeEmpty();
        order.Shipping.ServiceName.ShouldBe("PAC");
        order.Shipping.PriceCents.ShouldBe(2_450);
    }

    [Fact]
    public void The_label_is_mirrored_on_the_order_and_the_print_link_does_not_survive_erasure()
    {
        var shipping = new OrderShipping(ShippingProviders.MelhorEnvio, "1", "PAC", "Correios", 2_450, 8, 10, "52998224725");
        var (order, _) = Order.Place(OrderId.New(), Placement() with { Shipping = shipping }, Now).Value;

        order.RecordShippingLabel("generated", "ME1BR", "https://etiqueta.test/x", Now.AddHours(1));

        order.Shipping!.LabelStatus.ShouldBe("generated");
        order.Shipping.TrackingCode.ShouldBe("ME1BR");
        order.Shipping.LabelUrl.ShouldBe("https://etiqueta.test/x");

        order.ErasePersonalData(Now.AddDays(1));
        order.Shipping!.LabelUrl.ShouldBeEmpty();
        order.Shipping.TrackingCode.ShouldBe("ME1BR");

        // Depois de anonimizado o link não volta (ele carrega o endereço do destinatário).
        order.RecordShippingLabel("generated", "ME1BR", "https://etiqueta.test/y", Now.AddDays(2));
        order.Shipping!.LabelUrl.ShouldBeEmpty();
    }

    [Fact]
    public void An_order_without_national_shipping_ignores_the_label_mirror()
    {
        var (order, _) = Placed();

        order.RecordShippingLabel("generated", "ME1BR", "https://etiqueta.test/x", Now);

        order.Shipping.ShouldBeNull();
    }

    [Fact]
    public void Placed_order_is_pending_with_payment_deadline_and_event()
    {
        var (order, _) = Placed();

        order.Status.ShouldBe(OrderStatus.Pendente);
        order.TotalCents.ShouldBe(11_500);
        order.PaymentDeadline.ShouldBe(Now + Order.PaymentWindow);
        order.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<OrderPlaced>();
    }

    [Fact]
    public void Delivery_requires_an_address_and_totals_must_make_sense()
    {
        Order.Place(OrderId.New(), Placement(method: DeliveryMethod.Entrega), Now).Error.ShouldBe(OrderErrors.AddressRequired);
        Order.Place(OrderId.New(), Placement(discount: 10_001), Now).Error.ShouldBe(OrderErrors.DiscountAboveItems);
        Order.Place(OrderId.New(), Placement(discount: 10_000, fee: 0), Now).Error.ShouldBe(OrderErrors.TotalMustBePositive);
    }

    [Fact]
    public void Public_token_opens_the_order_and_only_its_hash_is_stored()
    {
        var (order, token) = Placed();

        order.CanBeReadWith(token).ShouldBeTrue();
        order.CanBeReadWith(token + "x").ShouldBeFalse();
        order.CanBeReadWith(null).ShouldBeFalse();
        order.AccessTokenHash.ShouldNotBe(token);
    }

    [Theory]
    [InlineData(OrderStatus.Pendente, OrderStatus.Confirmado, true)]
    [InlineData(OrderStatus.Pendente, OrderStatus.Entregue, true)]     // avanço pode pular etapas
    [InlineData(OrderStatus.EmEntrega, OrderStatus.EmPreparo, false)]  // nunca volta
    [InlineData(OrderStatus.Confirmado, OrderStatus.Confirmado, false)]
    [InlineData(OrderStatus.EmEntrega, OrderStatus.Cancelado, true)]
    [InlineData(OrderStatus.Entregue, OrderStatus.Cancelado, false)]  // final
    [InlineData(OrderStatus.Cancelado, OrderStatus.Confirmado, false)] // final
    public void Status_machine_moves_forward_or_cancels_from_non_final(OrderStatus from, OrderStatus to, bool allowed)
    {
        Order.CanMove(from, to).ShouldBe(allowed);
    }

    [Fact]
    public void Same_idempotency_key_is_a_no_op_and_expected_state_guards_concurrent_edits()
    {
        var (order, _) = Placed();

        order.ChangeStatus(OrderStatus.Confirmado, null, "master", null, OrderStatus.Pendente, "clique-1", Now).Value.ShouldNotBeNull();
        order.ChangeStatus(OrderStatus.Confirmado, null, "master", null, OrderStatus.Pendente, "clique-1", Now).Value.ShouldBeNull(); // replay
        order.History.Count.ShouldBe(2);

        order.ChangeStatus(OrderStatus.EmPreparo, null, "gerente", null, OrderStatus.Pendente, "clique-2", Now).Error.Code.ShouldBe("CONFLICT");
    }

    [Fact]
    public void Abandoned_only_after_deadline_while_pending()
    {
        var (order, _) = Placed();

        order.IsAbandonedAt(Now + Order.PaymentWindow - TimeSpan.FromSeconds(1)).ShouldBeFalse();
        order.IsAbandonedAt(Now + Order.PaymentWindow).ShouldBeTrue();
    }
}
