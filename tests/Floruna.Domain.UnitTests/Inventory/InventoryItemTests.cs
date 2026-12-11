using Floruna.Domain.Inventory;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Inventory;

public sealed class InventoryItemTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Now.AddHours(1);

    private static InventoryItem NewItem(string type = InventoryItemTypes.Material, int? shelfLife = 7) =>
        InventoryItem.Create(TenantId.New(), " rosa-verm ", " Rosa vermelha ", type, "stem", Now, true, shelfLife).Value;

    [Fact]
    public void Creating_normalizes_the_code_and_applies_the_defaults()
    {
        var item = InventoryItem.Create(TenantId.New(), " rosa-verm ", " Rosa vermelha ", InventoryItemTypes.Material, "stem", Now).Value;

        item.Code.ShouldBe("ROSA-VERM");
        item.Name.ShouldBe("Rosa vermelha");
        item.LotTracked.ShouldBeTrue();
        item.DefaultShelfLifeDays.ShouldBeNull();
        item.IsActive.ShouldBeTrue();
    }

    [Fact]
    public void A_default_shelf_life_needs_lot_tracking()
    {
        InventoryItem.Create(TenantId.New(), "A", "Rosa", InventoryItemTypes.Material, "stem", Now, lotTracked: false, defaultShelfLifeDays: 5)
            .Error.ShouldBe(InventoryItemErrors.ShelfLifeNeedsLots);
        InventoryItem.Create(TenantId.New(), "A", "Rosa", InventoryItemTypes.Material, "stem", Now, lotTracked: false).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void An_update_without_changes_does_not_touch_the_item()
    {
        var item = NewItem();

        var changed = item.Update(new InventoryItemPatch(Name: "Rosa vermelha", Code: "rosa-verm"), 0, Later);

        changed.Value.ShouldBeFalse();
        item.UpdatedAt.ShouldBe(Now);
    }

    [Fact]
    public void An_update_changes_only_what_was_sent_and_null_shelf_life_clears_it()
    {
        var item = NewItem();

        item.Update(new InventoryItemPatch(Name: "Rosa branca"), 0, Later).Value.ShouldBeTrue();
        item.Name.ShouldBe("Rosa branca");
        item.DefaultShelfLifeDays.ShouldBe(7);
        item.UpdatedAt.ShouldBe(Later);

        item.Update(new InventoryItemPatch(ShelfLifeProvided: true, DefaultShelfLifeDays: null), 0, Later).Value.ShouldBeTrue();
        item.DefaultShelfLifeDays.ShouldBeNull();
    }

    [Fact]
    public void Turning_off_lot_tracking_with_a_shelf_life_is_refused_and_leaves_the_item_intact()
    {
        var item = NewItem();

        item.Update(new InventoryItemPatch(LotTracked: false), 0, Later).Error.ShouldBe(InventoryItemErrors.ShelfLifeNeedsLots);

        item.LotTracked.ShouldBeTrue();
    }

    [Fact]
    public void A_linked_item_cannot_be_disabled_or_stop_being_a_finished_good()
    {
        var item = NewItem(InventoryItemTypes.FinishedGood);

        item.Update(new InventoryItemPatch(IsActive: false), 1, Later).Error.ShouldBe(InventoryItemErrors.DisableLinked);
        item.Update(new InventoryItemPatch(Type: InventoryItemTypes.Material), 1, Later).Error.ShouldBe(InventoryItemErrors.LinkedMustBeFinishedGood);
        item.IsActive.ShouldBeTrue();
        item.Type.ShouldBe(InventoryItemTypes.FinishedGood);

        item.Update(new InventoryItemPatch(IsActive: false), 0, Later).Value.ShouldBeTrue();
    }

    [Fact]
    public void Relinking_a_variant_points_it_to_the_new_item()
    {
        var first = Guid.NewGuid();
        var link = VariantInventoryLink.Create(TenantId.New(), Guid.NewGuid(), "var_111111111111111111111111", first, Now);

        link.Points(first).ShouldBeTrue();
        link.Points(Guid.NewGuid()).ShouldBeFalse();

        var second = Guid.NewGuid();
        link.Relink(link.ProductId, second, Later);

        link.Points(second).ShouldBeTrue();
        link.UpdatedAt.ShouldBe(Later);
    }
}
