using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Inventory;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Cotação de disponibilidade: pública, lê receita publicada e saldo, e não reserva nada.</summary>
[Collection(ApiCollection.Name)]
public sealed class AvailabilityTests(FlorunaApiFactory factory)
{
    private const string Quote = "/api/v1/availability/quote";

    private static object Line(Guid item, decimal quantity, decimal waste = 0, bool required = true, string? group = null) =>
        new { inventoryItemId = item, quantity, unit = "stem", expectedWastePercent = waste, required, flexibleGroup = group };

    private static async Task<string> PublishedAsync(StoreKit store, params object[] lines)
    {
        var (_, variantId) = await store.ProductWithVariantAsync();
        using var created = await (await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines })).ReadJsonAsync();
        var id = created.Data().GetProperty("composition").GetProperty("id").GetString();
        (await store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 1 })).StatusCode.ShouldBe(HttpStatusCode.Created);
        return variantId;
    }

    private static async Task<int> RemainingAsync(StoreKit store, Guid item)
    {
        var remaining = 0;
        await store.SeedAsync(async (db, _) => remaining = await db.InventoryLots.Where(l => l.InventoryItemId == item).SumAsync(l => l.Remaining));
        return remaining;
    }

    private static async Task<int> FailedEventsAsync(StoreKit store)
    {
        using var scope = store.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        return await db.OutboxMessages.CountAsync(m => m.TenantId == store.TenantId && m.Type.Contains("AvailabilityQuoteFailed"));
    }

    [Fact]
    public async Task A_public_quote_uses_the_published_recipe_with_waste_and_reserves_nothing()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 30);
        var variantId = await PublishedAsync(store, Line(rose, 10, waste: 10)); // 11 por unidade

        var response = await store.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 2, targetDate = "2030-05-12" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var quote = body.Data().GetProperty("availabilityQuote");
        quote.GetProperty("available").GetBoolean().ShouldBeTrue();
        quote.GetProperty("maxQuantity").GetInt32().ShouldBe(2); // 30 / 11
        quote.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldBe(["available"]);
        quote.GetProperty("shortages").GetArrayLength().ShouldBe(0);
        quote.GetProperty("contractVersion").GetString().ShouldBe("availability-quote/v1");
        quote.GetProperty("targetDate").GetString().ShouldBe("2030-05-12");
        quote.GetProperty("compositionVersionId").ValueKind.ShouldBe(JsonValueKind.String);
        quote.GetProperty("id").GetString().ShouldNotBeNullOrEmpty();
        quote.GetProperty("expiresAt").ValueKind.ShouldBe(JsonValueKind.String);
        quote.TryGetProperty("tenantId", out _).ShouldBeFalse();

        (await RemainingAsync(store, rose)).ShouldBe(30);
        (await FailedEventsAsync(store)).ShouldBe(0);

        using var refused = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 3, targetDate = "2030-05-12" })).ReadJsonAsync();
        var shortage = refused.Data().GetProperty("availabilityQuote");
        shortage.GetProperty("available").GetBoolean().ShouldBeFalse();
        shortage.GetProperty("maxQuantity").GetInt32().ShouldBe(2);
        shortage.GetProperty("reasons")[0].GetString().ShouldBe("insufficient_material");
        shortage.GetProperty("shortages")[0].GetProperty("needed").GetDecimal().ShouldBe(33m);
        shortage.GetProperty("shortages")[0].GetProperty("have").GetDecimal().ShouldBe(30m);
        (await FailedEventsAsync(store)).ShouldBe(1); // só a recusa vira evento
    }

    [Fact]
    public async Task Lots_that_expire_before_the_target_date_do_not_count()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 20, expiresAt: new DateTimeOffset(2030, 5, 11, 0, 0, 0, TimeSpan.Zero));
        var variantId = await PublishedAsync(store, Line(rose, 5));

        using var late = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 1, targetDate = "2030-05-12" })).ReadJsonAsync();
        late.Data().GetProperty("availabilityQuote").GetProperty("reasons")[0].GetString().ShouldBe("expired_lots");

        using var early = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 4, targetDate = "2030-05-10" })).ReadJsonAsync();
        early.Data().GetProperty("availabilityQuote").GetProperty("available").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_simple_variant_uses_its_linked_finished_good_and_a_flexible_group_needs_one_alternative()
    {
        var store = await StoreKit.CreateAsync(factory);
        var finished = await store.MaterialAsync(type: InventoryItemTypes.FinishedGood, stock: 3);
        var (_, simple) = await store.ProductWithVariantAsync();
        (await store.Admin.PutAsJsonAsync($"/api/v1/inventory-items/variants/{simple}/link", new { inventoryItemId = finished })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (var ok = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId = simple, quantity = 3, targetDate = "2030-05-12" })).ReadJsonAsync())
        {
            var quote = ok.Data().GetProperty("availabilityQuote");
            quote.GetProperty("available").GetBoolean().ShouldBeTrue();
            quote.GetProperty("compositionVersionId").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        using (var over = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId = simple, quantity = 4, targetDate = "2030-05-12" })).ReadJsonAsync())
        {
            over.Data().GetProperty("availabilityQuote").GetProperty("maxQuantity").GetInt32().ShouldBe(3);
        }

        var rose = await store.MaterialAsync(stock: 2);
        var tulip = await store.MaterialAsync(stock: 9);
        var grouped = await PublishedAsync(store, Line(rose, 3, group: "flor"), Line(tulip, 3, group: "flor"));
        using var flexible = await (await store.Shopper.PostAsJsonAsync(Quote, new { variantId = grouped, quantity = 3, targetDate = "2030-05-12" })).ReadJsonAsync();
        flexible.Data().GetProperty("availabilityQuote").GetProperty("available").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Invalid_input_and_unknown_variants_are_rejected_in_the_envelope()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (_, variantId) = await store.ProductWithVariantAsync();

        foreach (var body in new object[]
        {
            new { variantId, quantity = 0, targetDate = "2030-05-12" },
            new { variantId, quantity = 1000, targetDate = "2030-05-12" },
            new { variantId, quantity = 1, targetDate = "12/05/2030" },
            new { variantId, quantity = 1, targetDate = "2030-13-45" },
            new { quantity = 1, targetDate = "2030-05-12" },
        })
        {
            var response = await store.Shopper.PostAsJsonAsync(Quote, body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using var error = await response.ReadJsonAsync();
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("VALIDATION_ERROR");
        }

        // Variação sem receita publicada nem item vinculado.
        var none = await store.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 1, targetDate = "2030-05-12" });
        none.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Shopper.PostAsJsonAsync(Quote, new { variantId = "var_000000000000000000000000", quantity = 1, targetDate = "2030-05-12" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_quote_never_sees_another_stores_recipe_or_stock()
    {
        var owner = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var rose = await owner.MaterialAsync(stock: 50);
        var variantId = await PublishedAsync(owner, Line(rose, 1));

        (await owner.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 1, targetDate = "2030-05-12" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await other.Shopper.PostAsJsonAsync(Quote, new { variantId, quantity = 1, targetDate = "2030-05-12" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
