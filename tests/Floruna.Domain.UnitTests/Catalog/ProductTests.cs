using Floruna.Domain.Catalog;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Catalog;

public sealed class ProductTests
{
    private static readonly TenantId Store = TenantId.New();
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static ProductDraft Draft(
        long price = 19_900,
        long? discount = null,
        IReadOnlyList<VariantDraft>? variants = null,
        string name = "Buquê de Rosas Vermelhas",
        string? slug = null) => new(
        name, slug, "Doze rosas colombianas", "Buquê com doze rosas vermelhas e folhagens.",
        ProductCategory.Buques, [], price, discount, 8_000, ["https://cdn/rosa.webp"], 3, true, false, "buq-001", null,
        variants ?? []);

    [Fact]
    public void New_product_generates_slug_from_name_and_keeps_money_in_cents()
    {
        var product = Product.Create(Store, Draft(), Now).Value;

        product.Slug.Value.ShouldBe("buque-de-rosas-vermelhas");
        product.Price.ShouldBe(Money.FromCents(19_900));
        product.Sku.ShouldBe("BUQ-001");
        product.EffectivePrice.ShouldBe(product.Price);
    }

    [Theory]
    [InlineData(19_900)]
    [InlineData(25_000)]
    public void Discount_must_be_below_price(long discount)
    {
        Product.Create(Store, Draft(discount: discount), Now).Error.ShouldBe(CatalogErrors.DiscountNotBelowPrice);
    }

    [Fact]
    public void Effective_price_is_the_discount_when_present()
    {
        Product.Create(Store, Draft(discount: 15_000), Now).Value.EffectivePrice.ShouldBe(Money.FromCents(15_000));
    }

    [Fact]
    public void Variants_get_stable_ids_that_survive_a_rename()
    {
        var product = Product.Create(Store, Draft(variants: [new(null, "BUQ-P", "P", 15_900, null), new(null, null, "M", 19_900, null)]), Now).Value;
        var mediumId = product.Variants.Single(v => v.Label == "M").Id;
        mediumId.Value.ShouldMatch("^var_[0-9a-f]{24}$");

        product.Update(Draft(variants: [new(mediumId.Value, null, "Médio", 21_900, null)]), Now).IsSuccess.ShouldBeTrue();

        var renamed = product.Variants.ShouldHaveSingleItem();
        renamed.Id.ShouldBe(mediumId);
        renamed.Label.ShouldBe("Médio");
        renamed.Price.ShouldBe(Money.FromCents(21_900));
    }

    [Fact]
    public void Variant_without_id_matches_an_existing_one_by_label()
    {
        var product = Product.Create(Store, Draft(variants: [new(null, null, "M", 19_900, null)]), Now).Value;
        var id = product.Variants[0].Id;

        product.Update(Draft(variants: [new(null, null, " m ", 20_900, null)]), Now);

        product.Variants[0].Id.ShouldBe(id);
    }

    [Fact]
    public void Variant_id_from_another_product_is_rejected()
    {
        var product = Product.Create(Store, Draft(variants: [new(null, null, "M", 19_900, null)]), Now).Value;
        var foreign = VariantId.New().Value;

        product.Update(Draft(variants: [new(foreign, null, "G", 25_900, null)]), Now).Error.Code.ShouldBe("VALIDATION_ERROR");
    }

    [Fact]
    public void Variant_labels_and_skus_must_be_unique()
    {
        Product.Create(Store, Draft(variants: [new(null, null, "M", 1, null), new(null, null, "m", 2, null)]), Now)
            .Error.ShouldBe(CatalogErrors.DuplicateVariantLabel);
        Product.Create(Store, Draft(variants: [new(null, "X1", "P", 1, null), new(null, "x1", "G", 2, null)]), Now)
            .Error.ShouldBe(CatalogErrors.DuplicateVariantSku);
    }

    [Fact]
    public void At_most_twelve_variants()
    {
        var variants = Enumerable.Range(1, 13).Select(i => new VariantDraft(null, null, $"V{i}", 100, null)).ToList();

        Product.Create(Store, Draft(variants: variants), Now).Error.ShouldBe(CatalogErrors.TooManyVariants);
    }

    [Theory]
    [InlineData("Arranjo de Lírios & Orquídeas", "arranjo-de-lirios-orquideas")]
    [InlineData("  Cesta   Café da Manhã  ", "cesta-cafe-da-manha")]
    [InlineData("Girassóis!!!", "girassois")]
    public void Slugify_removes_accents_and_symbols(string name, string expected)
    {
        CatalogSlug.Slugify(name).ShouldBe(expected);
    }

    [Fact]
    public void Invalid_explicit_slug_is_rejected()
    {
        Product.Create(Store, Draft(slug: "Com Espaço"), Now).Error.Code.ShouldBe("VALIDATION_ERROR");
    }

    // ── Vídeos curtos (ADR-0005 do site) ──

    private static readonly ProductVideo Clip = new(
        "/uploads/6b1b5449c14141b41a69af98/0b9f2c1e-7a4d-4f3e-9c1a-2d5b8e6f7a10.mp4",
        "/uploads/6b1b5449c14141b41a69af98/5d1c3a9e-2b7f-4c60-8e1d-9a4f6b2c3d11.webp",
        18_400);

    [Fact]
    public void Product_starts_without_videos_and_keeps_them_when_the_draft_has_none()
    {
        var product = Product.Create(Store, Draft(), Now).Value;
        product.Videos.ShouldBeEmpty();

        product.Update(Draft() with { Videos = [Clip] }, Now).IsSuccess.ShouldBeTrue();
        product.Videos.ShouldBe([Clip]);

        // null = "não alterar" (PATCH); lista vazia = remover todos.
        product.Update(Draft() with { Videos = null }, Now).IsSuccess.ShouldBeTrue();
        product.Videos.ShouldBe([Clip]);
        product.Update(Draft() with { Videos = [] }, Now).IsSuccess.ShouldBeTrue();
        product.Videos.ShouldBeEmpty();
    }

    [Fact]
    public void At_most_three_videos()
    {
        Product.Create(Store, Draft() with { Videos = [Clip, Clip, Clip] }, Now).IsSuccess.ShouldBeTrue();
        Product.Create(Store, Draft() with { Videos = [Clip, Clip, Clip, Clip] }, Now).Error.ShouldBe(CatalogErrors.TooManyVideos);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(30_500)]
    [InlineData(-1)]
    public void Video_duration_must_be_between_half_a_second_and_thirty(int milliseconds)
    {
        Product.Create(Store, Draft() with { Videos = [Clip with { DurationMs = milliseconds }] }, Now).Error.ShouldBe(CatalogErrors.InvalidVideo);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(30_000)]
    public void Video_duration_bounds_are_inclusive(int milliseconds)
    {
        Product.Create(Store, Draft() with { Videos = [Clip with { DurationMs = milliseconds }] }, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Video_needs_address_and_poster()
    {
        Product.Create(Store, Draft() with { Videos = [Clip with { PosterUrl = " " }] }, Now).Error.ShouldBe(CatalogErrors.InvalidVideo);
        Product.Create(Store, Draft() with { Videos = [Clip with { Url = "" }] }, Now).Error.ShouldBe(CatalogErrors.InvalidVideo);
    }

    // ── Rascunho sem preço ──

    [Fact]
    public void Draft_without_price_is_allowed_only_while_inactive()
    {
        var draft = Product.Create(Store, Draft(price: 0) with { IsActive = false }, Now);
        draft.IsSuccess.ShouldBeTrue();
        draft.Value.PriceCents.ShouldBe(0);

        Product.Create(Store, Draft(price: 0), Now).Error.ShouldBe(CatalogErrors.PriceRequiredToActivate);
        draft.Value.Update(Draft(price: 0) with { IsActive = true }, Now).Error.ShouldBe(CatalogErrors.PriceRequiredToActivate);
        draft.Value.Update(Draft(price: 14_900) with { IsActive = true }, Now).IsSuccess.ShouldBeTrue();
    }
}
