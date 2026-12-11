using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Painel de métricas do lojista: KPIs, gráfico de faturamento e funil da vitrine.</summary>
[Collection(ApiCollection.Name)]
public sealed class MetricsTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Overview_reflects_the_sales_stock_and_movements_of_the_store()
    {
        var (admin, _) = await SoldStoreAsync(units: 5, sales: 2);

        using var body = await (await admin.GetAsync("/api/v1/metrics?days=7")).ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("period").GetProperty("days").GetInt32().ShouldBe(7);
        var sales = data.GetProperty("sales");
        sales.GetProperty("orders").GetInt64().ShouldBe(2);
        sales.GetProperty("revenue").GetInt64().ShouldBe(20_000);
        sales.GetProperty("averageTicket").GetInt64().ShouldBe(10_000);
        sales.GetProperty("revenueChange").GetDouble().ShouldBe(1);
        data.GetProperty("salesByOrigin").GetProperty("pdv").GetProperty("revenue").GetInt64().ShouldBe(20_000);
        data.GetProperty("salesByPayment").GetProperty("pix").GetProperty("orders").GetInt64().ShouldBe(2);
        data.GetProperty("topProducts")[0].GetProperty("units").GetInt64().ShouldBe(2);
        data.GetProperty("movements").GetProperty("venda").GetInt64().ShouldBe(2);
        data.GetProperty("inventory").GetProperty("units").GetInt64().ShouldBe(3);
        data.GetProperty("inventory").GetProperty("products").GetInt64().ShouldBe(1);
        data.GetProperty("ordersByStatus").GetProperty("entregue").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task Days_are_clamped_and_a_malformed_value_is_rejected()
    {
        var (admin, _) = await SoldStoreAsync(units: 1, sales: 0);

        using (var body = await (await admin.GetAsync("/api/v1/metrics?days=9999")).ReadJsonAsync())
        {
            body.Data().GetProperty("period").GetProperty("days").GetInt32().ShouldBe(365);
        }

        using (var chart = await (await admin.GetAsync("/api/v1/metrics/revenue-chart?days=500")).ReadJsonAsync())
        {
            chart.Data().GetProperty("data").GetArrayLength().ShouldBe(90);
        }

        (await admin.GetAsync("/api/v1/metrics?days=abc")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Revenue_chart_returns_one_entry_per_day_with_today_filled()
    {
        var (admin, _) = await SoldStoreAsync(units: 5, sales: 2);

        var response = await admin.GetAsync("/api/v1/metrics/revenue-chart?days=3");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var days = body.Data().GetProperty("data").EnumerateArray().ToList();
        days.Count.ShouldBe(3);
        days.Select(d => d.GetProperty("date").GetString()).ShouldBe(days.Select(d => d.GetProperty("date").GetString()).Order());
        days[^1].GetProperty("revenue").GetInt64().ShouldBe(20_000);
        days[^1].GetProperty("orders").GetInt64().ShouldBe(2);
        days[0].GetProperty("revenue").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task Funnel_counts_public_events_and_joins_the_orders_stage()
    {
        var (admin, shopper) = await SoldStoreAsync(units: 5, sales: 1);

        foreach (var evt in new[] { "view_product", "view_product", "view_product", "view_product", "add_to_cart", "begin_checkout" })
        {
            (await shopper.PostAsJsonAsync("/api/v1/metrics/funnel/track", new { @event = evt })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        using var body = await (await admin.GetAsync("/api/v1/metrics/funnel?days=30")).ReadJsonAsync();
        var stages = body.Data().GetProperty("stages").EnumerateArray().ToDictionary(s => s.GetProperty("key").GetString()!, s => s.GetProperty("count").GetInt64());
        stages["view_product"].ShouldBe(4);
        stages["add_to_cart"].ShouldBe(1);
        stages["begin_checkout"].ShouldBe(1);
        stages["purchase"].ShouldBe(1);
        body.Data().GetProperty("conversion").GetDouble().ShouldBe(0.25);
        body.Data().GetProperty("gmv").GetInt64().ShouldBe(10_000);
    }

    [Fact]
    public async Task Track_rejects_unknown_events_and_concurrent_hits_are_all_counted()
    {
        var (admin, shopper) = await SoldStoreAsync(units: 1, sales: 0);

        (await shopper.PostAsJsonAsync("/api/v1/metrics/funnel/track", new { @event = "hack" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await shopper.PostAsJsonAsync("/api/v1/metrics/funnel/track", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var hits = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => shopper.PostAsJsonAsync("/api/v1/metrics/funnel/track", new { @event = "add_to_cart" })));
        hits.ShouldAllBe(r => r.StatusCode == HttpStatusCode.NoContent);

        using var body = await (await admin.GetAsync("/api/v1/metrics/funnel")).ReadJsonAsync();
        body.Data().GetProperty("stages")[1].GetProperty("count").GetInt64().ShouldBe(10);
    }

    [Fact]
    public async Task Only_admins_read_metrics_and_stores_do_not_see_each_other()
    {
        var (_, shopper) = await SoldStoreAsync(units: 1, sales: 0);
        (await shopper.GetAsync("/api/v1/metrics")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await shopper.GetAsync("/api/v1/metrics/funnel")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var (otherAdmin, _) = await SoldStoreAsync(units: 1, sales: 0);
        using var body = await (await otherAdmin.GetAsync("/api/v1/metrics")).ReadJsonAsync();
        body.Data().GetProperty("sales").GetProperty("orders").GetInt64().ShouldBe(0);
    }

    /// <summary>Loja nova com um produto de R$ 100 e <paramref name="sales"/> vendas de balcão (PIX).</summary>
    private async Task<(HttpClient Admin, HttpClient Shopper)> SoldStoreAsync(int units, int sales)
    {
        var (slug, email) = await factory.SignupStoreAsync();
        var admin = factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        var created = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 10_000,
            cost = 4_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = units,
            isActive = true,
            isFeatured = false,
        });
        using var product = await created.ReadJsonAsync();
        var productId = product.Data().GetProperty("product").GetProperty("id").GetString()!;
        for (var i = 0; i < sales; i++)
        {
            var sale = await admin.PostAsJsonAsync("/api/v1/orders/pos", new { items = new[] { new { productId, quantity = 1 } }, payments = new[] { new { method = "pix", amount = 10_000 } } });
            sale.StatusCode.ShouldBe(HttpStatusCode.Created, await sale.Content.ReadAsStringAsync());
        }

        return (admin, factory.ForStore(slug));
    }
}
