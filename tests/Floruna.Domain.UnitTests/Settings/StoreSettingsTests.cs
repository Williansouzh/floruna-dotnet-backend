using Floruna.Domain.Settings;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Settings;

public sealed class StoreSettingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static readonly TenantId Store = new(Guid.CreateVersion7());

    [Fact]
    public void New_settings_start_with_the_nest_defaults()
    {
        var settings = StoreSettings.For(Store, Now);

        settings.TenantId.ShouldBe(Store);
        settings.GiftCardPriceCents.ShouldBe(StoreSettings.DefaultGiftCardPriceCents);
        settings.BouquetApprovalWindowMinutes.ShouldBe(StoreSettings.DefaultBouquetWindowMinutes);
        settings.DeliveryTimeCutoffHour.ShouldBe(StoreSettings.DefaultCutoffHour);
        settings.BouquetApprovalOnTimeout.ShouldBe("ship");
        settings.InventorySourceOfTruth.ShouldBe("product");
        settings.ThemeJson.ShouldBe("{}");
        settings.CreatedAt.ShouldBe(Now);
    }

    [Fact]
    public void Scalar_patch_only_changes_the_fields_it_carries()
    {
        var settings = StoreSettings.For(Store, Now);
        settings.UpdateScalars(new StoreSettingsPatch(WhatsappNumber: "5511999990000", DeliveryFeeCents: 1_500), Now);

        settings.UpdateScalars(new StoreSettingsPatch(DeliveryTimeCutoffHour: 18), Now.AddMinutes(5));

        settings.WhatsappNumber.ShouldBe("5511999990000");
        settings.DeliveryFeeCents.ShouldBe(1_500);
        settings.DeliveryTimeCutoffHour.ShouldBe(18);
        settings.GiftCardPriceCents.ShouldBe(StoreSettings.DefaultGiftCardPriceCents);
        settings.UpdatedAt.ShouldBe(Now.AddMinutes(5));
    }

    [Fact]
    public void Document_update_keeps_the_documents_that_were_not_sent()
    {
        var settings = StoreSettings.For(Store, Now);
        settings.UpdateDocuments("{\"primaryColor\":\"#112233\"}", "[]", null, null, null, Now);

        settings.UpdateDocuments(null, null, null, "[{\"key\":\"company\"}]", null, Now);

        settings.ThemeJson.ShouldBe("{\"primaryColor\":\"#112233\"}");
        settings.OrderFieldsJson.ShouldBe("[{\"key\":\"company\"}]");
        settings.SavedThemesJson.ShouldBe("[]");
    }
}
