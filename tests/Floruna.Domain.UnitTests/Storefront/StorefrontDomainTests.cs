using Floruna.Domain.Storefront;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Storefront;

public sealed class CampaignTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);

    private static CampaignSpec Spec(bool published = true, int startsInDays = -1, int endsInDays = 5, string? slug = null, string name = "Dia das Mães 2026") =>
        new(name, slug, published, Now.AddDays(startsInDays), Now.AddDays(endsInDays), "Hero", "Sub", string.Empty, "Ver", string.Empty, "#c67b6a",
            "Frete grátis", true, "Seleção", []);

    [Fact]
    public void Slug_comes_from_the_name_and_dates_are_stored_in_utc()
    {
        var campaign = Campaign.Create(TenantId.New(), Spec() with { StartsAt = new DateTimeOffset(2026, 5, 4, 9, 0, 0, TimeSpan.FromHours(-3)) }, Now).Value;

        campaign.Slug.ShouldBe("dia-das-maes-2026");
        campaign.StartsAt.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void Layout_defaults_to_padrao_so_existing_campaigns_do_not_change()
    {
        var campaign = Campaign.Create(TenantId.New(), Spec(), Now).Value;

        campaign.Layout.ShouldBe(CampaignLayouts.Default);
        campaign.Layout.ShouldBe("padrao");
    }

    [Theory]
    [InlineData("flor_centro")]
    [InlineData("flor_cheia")]
    [InlineData("flor_editorial")]
    [InlineData("flor_slides")]
    public void Every_flower_layout_is_accepted_and_fits_the_column(string layout)
    {
        CampaignLayouts.All.ShouldContain(layout);
        layout.Length.ShouldBeLessThanOrEqualTo(20); // varchar(20): um valor maior estouraria no banco, não na validação.

        var campaign = Campaign.Create(TenantId.New(), Spec() with { Layout = layout }, Now).Value;
        campaign.Layout.ShouldBe(layout);
    }

    [Fact]
    public void Flower_layout_names_stay_distinct_from_the_default_and_reject_lookalikes()
    {
        CampaignLayouts.All.Distinct().Count().ShouldBe(CampaignLayouts.All.Count);
        CampaignLayouts.IsValid("flor_cheia ").ShouldBeFalse();
        CampaignLayouts.IsValid("FLOR_CHEIA").ShouldBeFalse();
        CampaignLayouts.IsValid("flor_slide").ShouldBeFalse();
    }

    [Fact]
    public void Layout_em_flor_is_accepted_on_create_and_update()
    {
        var campaign = Campaign.Create(TenantId.New(), Spec() with { Layout = CampaignLayouts.EmFlor }, Now).Value;
        campaign.Layout.ShouldBe("em_flor");

        campaign.Update(Spec() with { Layout = CampaignLayouts.Default }, Now).IsSuccess.ShouldBeTrue();
        campaign.Layout.ShouldBe("padrao");
    }

    [Theory]
    [InlineData("")]
    [InlineData("EM_FLOR")]
    [InlineData("imersivo")]
    public void Unknown_layout_is_rejected(string layout)
    {
        var failed = Campaign.Create(TenantId.New(), Spec() with { Layout = layout }, Now);

        failed.IsFailure.ShouldBeTrue();
        failed.Error.ShouldBe(Campaign.InvalidLayout);
    }

    [Fact]
    public void A_rejected_layout_leaves_the_campaign_untouched()
    {
        var campaign = Campaign.Create(TenantId.New(), Spec() with { Layout = CampaignLayouts.EmFlor }, Now).Value;

        campaign.Update(Spec(name: "Outro nome") with { Layout = "nope" }, Now).IsFailure.ShouldBeTrue();

        campaign.Layout.ShouldBe("em_flor");
        campaign.Name.ShouldBe("Dia das Mães 2026");
    }

    [Fact]
    public void End_must_be_after_start()
    {
        var failed = Campaign.Create(TenantId.New(), Spec() with { EndsAt = Now.AddDays(-1), StartsAt = Now.AddDays(-1) }, Now);

        failed.IsFailure.ShouldBeTrue();
        failed.Error.ShouldBe(Campaign.EndBeforeStart);
    }

    [Theory]
    [InlineData(true, -1, 5, CampaignStates.Active, true)]
    [InlineData(false, -1, 5, CampaignStates.Draft, false)]
    [InlineData(true, 1, 5, CampaignStates.Scheduled, false)]
    [InlineData(true, -5, -1, CampaignStates.Ended, false)]
    public void State_is_derived_from_published_and_the_window(bool published, int starts, int ends, string state, bool activeNow)
    {
        var campaign = Campaign.Create(TenantId.New(), Spec(published, starts, ends), Now).Value;

        campaign.State(Now).ShouldBe(state);
        campaign.IsActiveNow(Now).ShouldBe(activeNow);
    }

    [Fact]
    public void Window_edges_are_inclusive()
    {
        var campaign = Campaign.Create(TenantId.New(), Spec(), Now).Value;

        campaign.IsActiveNow(campaign.StartsAt).ShouldBeTrue();
        campaign.IsActiveNow(campaign.EndsAt).ShouldBeTrue();
        campaign.IsActiveNow(campaign.EndsAt.AddTicks(1)).ShouldBeFalse();
    }

    [Fact]
    public void Curated_products_keep_their_order()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        var campaign = Campaign.Create(TenantId.New(), Spec() with { ProductIds = ids }, Now).Value;

        campaign.ProductIds.ShouldBe(ids);
    }
}

public sealed class ReviewTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(9, 2, 4.5)]
    [InlineData(14, 3, 4.7)]
    [InlineData(13, 3, 4.3)]
    public void Average_has_one_decimal_place(long sum, int count, double expected) =>
        ReviewStats.Average(sum, count).ShouldBe((decimal)expected);

    [Fact]
    public void Occasions_match_the_nest_contract()
    {
        ReviewOccasions.All.Count.ShouldBe(10);
        ReviewOccasions.IsValid("maes").ShouldBeTrue();
        ReviewOccasions.IsValid("inventada").ShouldBeFalse();
        ReviewOccasions.All.Single(o => o.Value == "luto").Label.ShouldBe("Homenagem");
    }

    [Fact]
    public void Moderation_is_idempotent_and_the_email_is_normalized()
    {
        var review = new Review(TenantId.New(), Guid.NewGuid(), Guid.NewGuid(), "Ana", " Ana@Teste.com ", 5, "Lindo", null, "maes", DateTimeOffset.UnixEpoch);

        review.IsApproved.ShouldBeFalse();
        review.Approve();
        review.Approve();
        review.Pin(true);
        review.Reply("Obrigada!");

        (review.IsApproved, review.IsPinned, review.AdminReply, review.CustomerEmail).ShouldBe((true, true, "Obrigada!", "ana@teste.com"));
    }
}

public sealed class StorefrontSettingsTests
{
    [Fact]
    public void Cutoff_defaults_to_16h_and_is_validated()
    {
        var settings = new StorefrontSettings(TenantId.New());
        settings.CutoffHour.ShouldBe(16);

        settings.Set(null, 24).IsFailure.ShouldBeTrue();
        settings.Set(Guid.NewGuid(), 12).IsSuccess.ShouldBeTrue();
        settings.CutoffHour.ShouldBe(12);
        settings.Set(null, null).IsSuccess.ShouldBeTrue(); // sem hora nova: mantém a atual
        settings.CutoffHour.ShouldBe(12);
        settings.DailyPickProductId.ShouldBeNull();
    }
}

public sealed class PickupAndShowcaseTests
{
    [Fact]
    public void Pickup_point_trims_and_updates()
    {
        var now = DateTimeOffset.UnixEpoch;
        var point = new PickupPoint(TenantId.New(), new PickupPointSpec(" Loja Centro ", "Rua A", "10", string.Empty, "Centro", "São Paulo", "SP", "01310-100", string.Empty, true), now);
        point.Name.ShouldBe("Loja Centro");

        point.Update(new PickupPointSpec("Loja Sul", "Rua B", "20", string.Empty, "Sul", "São Paulo", "SP", "01310-100", "Seg–Sex", false), now.AddDays(1));

        (point.Name, point.IsActive, point.UpdatedAt).ShouldBe(("Loja Sul", false, now.AddDays(1)));
    }

    [Fact]
    public void Showcase_item_is_global_and_updatable()
    {
        var item = new ShowcaseItem(" Jardim Secreto ", "https://cdn.test/a.webp", string.Empty, string.Empty, 2, true, DateTimeOffset.UnixEpoch);
        item.StoreName.ShouldBe("Jardim Secreto");

        item.Update("Jardim", "https://cdn.test/b.webp", string.Empty, string.Empty, 1, false, DateTimeOffset.UnixEpoch.AddDays(1));

        (item.Order, item.Active).ShouldBe((1, false));
        typeof(Floruna.SharedKernel.ITenantOwned).IsAssignableFrom(typeof(ShowcaseItem)).ShouldBeFalse();
    }
}
