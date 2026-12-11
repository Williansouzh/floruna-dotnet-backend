using Floruna.Domain.Finance;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Finance;

public sealed class FinancialEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static FinancialEntry Entry(long amount = 10_000, DateTimeOffset? due = null) =>
        FinancialEntry.Create(TenantId.New(), new FinancialEntryDraft("payable", "Aluguel", "other", string.Empty, string.Empty, null, due ?? Now.AddDays(5), null, amount, string.Empty),
            new FinancialOrigin("manual", string.Empty, 1, "manual:1"), "Dona", Now).Value;

    [Fact]
    public void Settlement_moves_the_balance_and_the_status_follows_it()
    {
        var entry = Entry();

        entry.Settle(4_000, Now).IsSuccess.ShouldBeTrue();
        (entry.Status, entry.SettledAmount, entry.OpenAmount).ShouldBe(("partial", 4_000L, 6_000L));
        entry.Settle(6_000, Now).IsSuccess.ShouldBeTrue();
        entry.Status.ShouldBe("settled");
        entry.Settle(1, Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Settlement_above_the_open_amount_or_on_a_canceled_entry_is_refused()
    {
        var entry = Entry();
        entry.Settle(10_001, Now).Error.Type.ShouldBe(ErrorType.Validation);
        entry.Cancel("erro", Now).IsSuccess.ShouldBeTrue();
        entry.Settle(1, Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Reversal_returns_the_amount_and_goes_back_to_scheduled_or_overdue()
    {
        var future = Entry();
        future.Settle(10_000, Now);
        future.Reverse(10_000, Now);
        (future.Status, future.OpenAmount, future.SettledAmount).ShouldBe(("scheduled", 10_000L, 0L));

        var late = Entry(due: Now.AddDays(-1));
        late.Settle(3_000, Now);
        late.Settle(2_000, Now);
        late.Reverse(2_000, Now);
        late.Status.ShouldBe("partial");
        late.Reverse(3_000, Now);
        late.Status.ShouldBe("overdue");
    }

    [Fact]
    public void Entry_with_settlements_cannot_be_canceled()
    {
        var entry = Entry();
        entry.Settle(1_000, Now);
        entry.Cancel("erro", Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Invalid_direction_or_amount_is_refused()
    {
        var draft = new FinancialEntryDraft("sideways", "X", "other", string.Empty, string.Empty, null, Now, null, 100, string.Empty);
        FinancialEntry.Create(TenantId.New(), draft, new FinancialOrigin("manual", string.Empty, 1, "k"), "x", Now).IsFailure.ShouldBeTrue();
        FinancialEntry.Create(TenantId.New(), draft with { Direction = "payable", Amount = 0 }, new FinancialOrigin("manual", string.Empty, 1, "k"), "x", Now).IsFailure.ShouldBeTrue();
    }
}

public sealed class PurchaseOrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Rose = Guid.NewGuid();

    private static Supplier Supplier() =>
        Domain.Finance.Supplier.Create(TenantId.New(), new SupplierData("Holambra", string.Empty, "12.345.678/0001-90", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty), Now).Value;

    private static Result<PurchaseOrder> Purchase(Supplier supplier, params long[] plan) =>
        PurchaseOrder.Create(TenantId.New(), "CP-1", supplier, [new PurchaseItem(Rose, "Rosa", 10, 0, 500, null)], 1_000, 500,
            [.. plan.Select(p => (Now.AddDays(30), p))], null, string.Empty, "Dona", Now);

    [Fact]
    public void Installments_must_add_up_to_items_plus_freight_minus_discount()
    {
        var supplier = Supplier();
        supplier.Document.ShouldBe("12345678000190");
        Purchase(supplier, 5_000).IsFailure.ShouldBeTrue();
        var purchase = Purchase(supplier, 3_000, 2_500).Value;
        purchase.Total.ShouldBe(5_500);
        purchase.PaymentPlan.Select(p => p.Installment).ShouldBe([1, 2]);
    }

    [Fact]
    public void Archived_supplier_cannot_receive_a_purchase()
    {
        var supplier = Supplier();
        supplier.Archive(Now);
        Purchase(supplier, 5_500).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Receipt_cannot_exceed_what_was_ordered_and_received_is_derived_from_receipts()
    {
        var purchase = Purchase(Supplier(), 5_500).Value;
        purchase.PlanReceipt([(Rose, 1, null, null)]).IsFailure.ShouldBeTrue(); // ainda é rascunho
        purchase.MarkOrdered([Guid.NewGuid()], Now).IsSuccess.ShouldBeTrue();
        purchase.MarkOrdered([], Now).IsFailure.ShouldBeTrue();

        purchase.PlanReceipt([(Rose, 6, null, null), (Rose, 5, null, null)]).IsFailure.ShouldBeTrue();
        purchase.PlanReceipt([(Guid.NewGuid(), 1, null, null)]).IsFailure.ShouldBeTrue();
        var lines = purchase.PlanReceipt([(Rose, 4, 550L, null)]).Value;
        lines.Single().UnitCost.ShouldBe(550);

        purchase.ApplyReceipts(new Dictionary<Guid, int> { [Rose] = 4 }, Now);
        purchase.Status.ShouldBe("partially_received");
        purchase.Items.Single().ReceivedQuantity.ShouldBe(4);
        purchase.PlanReceipt([(Rose, 7, null, null)]).IsFailure.ShouldBeTrue();

        purchase.ApplyReceipts(new Dictionary<Guid, int> { [Rose] = 10 }, Now);
        purchase.Status.ShouldBe("received");
        purchase.CanReceive.ShouldBeFalse();
    }
}
