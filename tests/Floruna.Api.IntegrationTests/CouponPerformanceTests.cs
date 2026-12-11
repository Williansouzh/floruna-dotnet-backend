using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary><c>GET /coupons/:id/performance</c>: usos, receita, desconto concedido e clientes únicos.</summary>
[Collection(ApiCollection.Name)]
public sealed class CouponPerformanceTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Performance_sums_the_redemptions_of_the_coupon_and_counts_distinct_buyers()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 10, price: 10_000);
        var couponId = await CouponAsync(store, "VALEU10");
        await CouponAsync(store, "OUTRO");

        await PlaceWithCouponAsync(store, product, "VALEU10", "ana@cliente.com.br");
        await PlaceWithCouponAsync(store, product, "VALEU10", "ana@cliente.com.br");
        await PlaceWithCouponAsync(store, product, "VALEU10", "bia@cliente.com.br");
        await PlaceWithCouponAsync(store, product, "OUTRO", "caio@cliente.com.br");

        var response = await store.Admin.GetAsync($"/api/v1/coupons/{couponId}/performance");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("coupon").GetProperty("id").GetString().ShouldBe(couponId);
        data.GetProperty("coupon").GetProperty("code").GetString().ShouldBe("VALEU10");
        data.GetProperty("coupon").GetProperty("ruleType").GetString().ShouldBe("manual");
        data.GetProperty("uses").GetInt32().ShouldBe(3);
        data.GetProperty("discountGiven").GetInt64().ShouldBe(3_000);
        data.GetProperty("revenue").GetInt64().ShouldBe(27_000);
        data.GetProperty("uniqueCustomers").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task An_unused_coupon_reports_zeros_and_other_stores_cannot_read_it()
    {
        var store = await StoreKit.CreateAsync(factory);
        var couponId = await CouponAsync(store, "NUNCAUSADO");

        using (var body = await store.GetJsonAsync($"/api/v1/coupons/{couponId}/performance"))
        {
            body.Data().GetProperty("uses").GetInt32().ShouldBe(0);
            body.Data().GetProperty("revenue").GetInt64().ShouldBe(0);
            body.Data().GetProperty("uniqueCustomers").GetInt32().ShouldBe(0);
        }

        var other = await StoreKit.CreateAsync(factory);
        (await other.Admin.GetAsync($"/api/v1/coupons/{couponId}/performance")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Shopper.GetAsync($"/api/v1/coupons/{couponId}/performance")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> CouponAsync(StoreKit store, string code)
    {
        var created = await store.Admin.PostAsJsonAsync("/api/v1/coupons", new { code, type = "fixed", value = 1_000 });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var body = await created.ReadJsonAsync();
        return body.Data().GetProperty("coupon").GetProperty("id").GetString()!;
    }

    private static async Task PlaceWithCouponAsync(StoreKit store, string productId, string coupon, string email)
    {
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = "Cliente Cupom",
            customerPhone = "11999990000",
            customerEmail = email,
            items = new[] { new { productId, quantity = 1 } },
            deliveryMethod = "retirada",
            couponCode = coupon,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }
}
