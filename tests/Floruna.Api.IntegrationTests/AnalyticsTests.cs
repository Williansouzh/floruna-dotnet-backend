using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Projeções operacionais: catálogo, série diária (margem, perdas) e reconstrução.</summary>
[Collection(ApiCollection.Name)]
public sealed class AnalyticsTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Catalog_lists_the_five_operational_metrics()
    {
        var (admin, _) = await StoreAsync();

        using var body = await (await admin.GetAsync("/api/v1/analytics/catalog")).ReadJsonAsync();
        var metrics = body.Data().GetProperty("metrics").EnumerateArray().Select(m => m.GetProperty("metric").GetString()).ToList();
        metrics.ShouldBe(["promise", "waste", "margin", "assembly", "delivery"]);
        body.Data().GetProperty("metrics")[2].GetProperty("counters").GetArrayLength().ShouldBe(4);
    }

    [Fact]
    public async Task Margin_series_sums_revenue_and_waste_cost_with_rates_computed_on_read()
    {
        var (admin, productId) = await StoreAsync(stock: 10, cost: 4_000);
        for (var i = 0; i < 2; i++)
        {
            (await admin.PostAsJsonAsync("/api/v1/orders/pos", new { items = new[] { new { productId, quantity = 1 } }, payments = new[] { new { method = "pix", amount = 10_000 } } }))
                .StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        (await admin.PostAsJsonAsync($"/api/v1/stock/{productId}/loss", new { quantity = 1, note = "murchou" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var body = await (await admin.GetAsync("/api/v1/analytics/operational?metric=margin&days=7")).ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("metric").GetString().ShouldBe("margin");
        data.GetProperty("days").GetInt32().ShouldBe(7);
        var totals = data.GetProperty("totals");
        totals.GetProperty("orders").GetInt64().ShouldBe(2);
        totals.GetProperty("revenueCents").GetInt64().ShouldBe(20_000);
        data.GetProperty("series").GetArrayLength().ShouldBe(1);
        data.GetProperty("series")[0].GetProperty("dimension").GetString().ShouldBe(string.Empty);
        var rates = data.GetProperty("rates");
        rates.GetProperty("averageTicketCents").GetDouble().ShouldBe(10_000);
        var waste = totals.TryGetProperty("wasteCostCents", out var w) ? w.GetInt64() : 0;
        rates.GetProperty("grossMarginCents").GetDouble().ShouldBe(20_000 - waste);
    }

    [Fact]
    public async Task Waste_series_groups_losses_under_the_default_cause()
    {
        var (admin, productId) = await StoreAsync(stock: 10, cost: 500);
        (await admin.PostAsJsonAsync($"/api/v1/stock/{productId}/loss", new { quantity = 2, note = "quebrou" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var body = await (await admin.GetAsync("/api/v1/analytics/operational?metric=waste")).ReadJsonAsync();
        body.Data().GetProperty("totals").GetProperty("quantity").GetInt64().ShouldBe(2);
        body.Data().GetProperty("series")[0].GetProperty("dimension").GetString().ShouldBe("outro");
        body.Data().GetProperty("days").GetInt32().ShouldBe(30);
    }

    [Fact]
    public async Task Unknown_metric_falls_back_to_margin_days_are_clamped_and_empty_metrics_have_null_rates()
    {
        var (admin, _) = await StoreAsync();

        using (var body = await (await admin.GetAsync("/api/v1/analytics/operational?metric=nope&days=999")).ReadJsonAsync())
        {
            body.Data().GetProperty("metric").GetString().ShouldBe("margin");
            body.Data().GetProperty("days").GetInt32().ShouldBe(90);
        }

        using var delivery = await (await admin.GetAsync("/api/v1/analytics/operational?metric=delivery")).ReadJsonAsync();
        delivery.Data().GetProperty("series").GetArrayLength().ShouldBe(0);
        delivery.Data().GetProperty("rates").GetProperty("failureRate").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Rebuild_defaults_to_seven_days_and_validates_the_range()
    {
        var (admin, _) = await StoreAsync();

        using (var body = await (await admin.PostAsJsonAsync("/api/v1/analytics/rebuild", new { })).ReadJsonAsync())
        {
            body.Data().GetProperty("days").GetInt32().ShouldBe(7);
            body.Data().GetProperty("metrics").GetInt32().ShouldBe(5);
        }

        using (var body = await (await admin.PostAsJsonAsync("/api/v1/analytics/rebuild", new { days = 30 })).ReadJsonAsync())
        {
            body.Data().GetProperty("days").GetInt32().ShouldBe(30);
        }

        (await admin.PostAsJsonAsync("/api/v1/analytics/rebuild", new { days = 91 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/v1/analytics/rebuild", new { days = 0 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Analytics_is_for_admins_and_scoped_to_the_store()
    {
        var signup = await factory.SignupStoreAsync();
        var anonymous = factory.ForStore(signup.Slug);
        var (admin, productId) = await StoreAsync(signup, stock: 3);
        (await anonymous.GetAsync("/api/v1/analytics/catalog")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await admin.PostAsJsonAsync("/api/v1/orders/pos", new { items = new[] { new { productId, quantity = 1 } }, payments = new[] { new { method = "pix", amount = 10_000 } } });

        var (other, _) = await StoreAsync();
        using var body = await (await other.GetAsync("/api/v1/analytics/operational?metric=margin")).ReadJsonAsync();
        body.Data().GetProperty("series").GetArrayLength().ShouldBe(0);
    }

    private async Task<(HttpClient Admin, string ProductId)> StoreAsync(int stock = 1, long cost = 4_000) =>
        await StoreAsync(await factory.SignupStoreAsync(), stock, cost);

    private async Task<(HttpClient Admin, string ProductId)> StoreAsync((string Slug, string Email) signup, int stock = 1, long cost = 4_000)
    {
        var (slug, email) = signup;
        var admin = factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        var created = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 10_000,
            cost,
            images = new[] { "https://cdn.test/1.webp" },
            stock,
            isActive = true,
            isFeatured = false,
        });
        using var product = await created.ReadJsonAsync();
        return (admin, product.Data().GetProperty("product").GetProperty("id").GetString()!);
    }
}
