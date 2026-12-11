using System.Net;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderExportTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Csv_export_streams_the_orders_with_bom_semicolons_and_formula_guard()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(price: 12_550);
        await store.PlaceAsync(product, 2, name: "=HYPERLINK(\"x\")");

        var response = await store.Admin.GetAsync("/api/v1/orders/export/csv");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        response.Content.Headers.ContentDisposition!.FileName.ShouldStartWith("pedidos-");
        var csv = System.Text.Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()); // sem decodificar o BOM
        csv.ShouldStartWith("\uFEFFID;Data;Cliente");
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        lines[1].ShouldContain("\"'=HYPERLINK(\"\"x\"\")\"");
        lines[1].ShouldContain("\"Pendente\"");
        lines[1].ShouldContain("\"251,00\"");
        lines[1].ShouldContain("x2");
    }

    [Fact]
    public async Task Csv_export_is_staff_only()
    {
        var store = await StoreKit.CreateAsync(factory);
        (await store.Shopper.GetAsync("/api/v1/orders/export/csv")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Realtime_ticket_requires_the_order_token_and_carries_the_order_claims()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (id, token) = await store.PlaceAsync(await store.ProductAsync());

        (await store.Shopper.GetAsync($"/api/v1/orders/{id}/realtime-ticket")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await store.Shopper.GetAsync($"/api/v1/orders/{id}/realtime-ticket?token=errado")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var ok = await store.Shopper.GetAsync($"/api/v1/orders/{id}/realtime-ticket?token={token}");
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await ok.ReadJsonAsync();
        using var claims = TestApi.JwtPayload(body.Data().GetProperty("ticket").GetString()!);
        claims.RootElement.GetProperty("purpose").GetString().ShouldBe("order-realtime");
        claims.RootElement.GetProperty("orderId").GetString().ShouldBe(id);
        claims.RootElement.GetProperty("tenantId").GetString().ShouldBe(store.TenantId.ToString());
    }
}
