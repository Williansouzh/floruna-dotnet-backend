using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Integrations;
using Floruna.Infrastructure.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Eventos de catálogo, estoque e entrega chegam ao parceiro no nome e no corpo do contrato do Nest.</summary>
[Collection(ApiCollection.Name)]
public sealed class WebhookCatalogEventsTests(FlorunaApiFactory factory)
{
    private static readonly string DeliveryDay = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private FakeWebhookTransport Transport => factory.Services.GetRequiredService<FakeWebhookTransport>();

    private static string NewUrl() => $"https://hooks.parceiro.com.br/{Guid.NewGuid():N}";

    private static async Task SubscribeAsync(StoreKit store, string url, params string[] events)
    {
        var response = await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookUrl = url, webhookActive = true, webhookEvents = events });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task DrainAsync()
    {
        var processor = factory.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }
    }

    /// <summary>Corpos recebidos, por evento, na ordem de entrega.</summary>
    private List<(string Event, JsonElement Data)> Received(string url) =>
        [.. Transport.To(url).Select(s =>
        {
            using var doc = JsonDocument.Parse(s.Body);
            return (doc.RootElement.GetProperty("event").GetString()!, doc.RootElement.GetProperty("data").Clone());
        })];

    private static async Task<string> CreateAsync(HttpClient admin, string path, object body, string envelope)
    {
        var response = await admin.PostAsJsonAsync(path, body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var json = await response.ReadJsonAsync();
        return json.Data().GetProperty(envelope).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Categories_collections_and_variants_publish_the_catalog_contract()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await SubscribeAsync(store, url,
            "catalog.category.created", "catalog.category.disabled", "catalog.category.deleted",
            "catalog.collection.created", "catalog.collection.membership-changed",
            "catalog.variant.created", "catalog.variant.updated", "catalog.variant.disabled");

        var category = await CreateAsync(store.Admin, "/api/v1/categories", new { name = "Arranjos de mesa" }, "category");
        (await store.Admin.PatchAsJsonAsync($"/api/v1/categories/{category}", new { isActive = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.DeleteAsync($"/api/v1/categories/{category}")).IsSuccessStatusCode.ShouldBeTrue();

        var product = await store.ProductAsync();
        var withVariants = await store.Admin.PutAsJsonAsync($"/api/v1/products/{product}", new
        {
            variants = new[] { new { label = "Pequeno", price = 9_000 }, new { label = "Grande", price = 15_000 } },
        });
        withVariants.StatusCode.ShouldBe(HttpStatusCode.OK, await withVariants.Content.ReadAsStringAsync());
        using (var body = await withVariants.ReadJsonAsync())
        {
            var variants = body.Data().GetProperty("product").GetProperty("variants");
            var small = variants.EnumerateArray().Single(v => v.GetProperty("label").GetString() == "Pequeno").GetProperty("id").GetString();
            var large = variants.EnumerateArray().Single(v => v.GetProperty("label").GetString() == "Grande").GetProperty("id").GetString();
            var changed = await store.Admin.PutAsJsonAsync($"/api/v1/products/{product}", new
            {
                variants = new object[] { new { id = small, label = "Pequeno", price = 9_500 }, new { id = large, label = "Grande", price = 15_000, isActive = false } },
            });
            changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());
        }

        var collection = await CreateAsync(store.Admin, "/api/v1/collections", new { name = "Dia das Mães", isActive = true }, "collection");
        (await store.Admin.PutAsJsonAsync($"/api/v1/collections/{collection}/products", new { productIds = new[] { product } })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.DeleteAsync($"/api/v1/products/{product}")).IsSuccessStatusCode.ShouldBeTrue();
        await DrainAsync();

        var received = Received(url);
        var types = received.Select(r => r.Event).ToList();
        types.Count(t => t == "catalog.variant.created").ShouldBe(2);
        types.Count(t => t == "catalog.variant.updated").ShouldBe(1);
        types.Count(t => t == "catalog.variant.disabled").ShouldBe(3); // desativada no PUT + as duas na exclusão do produto
        types.Count(t => t == "catalog.collection.membership-changed").ShouldBe(2);

        var created = received.Single(r => r.Event == "catalog.category.created").Data;
        created.GetProperty("categoryId").GetString().ShouldBe(category);
        created.GetProperty("name").GetString().ShouldBe("Arranjos de mesa");
        created.GetProperty("slug").GetString().ShouldBe("arranjos-de-mesa");
        created.GetProperty("isActive").GetBoolean().ShouldBeTrue();
        received.Single(r => r.Event == "catalog.category.disabled").Data.GetProperty("isActive").GetBoolean().ShouldBeFalse();
        received.Single(r => r.Event == "catalog.category.deleted").Data.GetProperty("categoryId").GetString().ShouldBe(category);

        var updated = received.Single(r => r.Event == "catalog.variant.updated").Data;
        updated.GetProperty("productId").GetString().ShouldBe(product);
        updated.GetProperty("label").GetString().ShouldBe("Pequeno");
        updated.GetProperty("price").GetInt64().ShouldBe(9_500);
        updated.GetProperty("changedFields").EnumerateArray().Select(f => f.GetString()).ShouldBe(["price"]);
        var largeDisabled = received.Where(r => r.Event == "catalog.variant.disabled" && r.Data.GetProperty("label").GetString() == "Grande").Select(r => r.Data).ToList();
        largeDisabled.Count.ShouldBe(2); // desativada no PUT e de novo quando o produto é apagado
        largeDisabled.ShouldAllBe(d => !d.GetProperty("isActive").GetBoolean() && d.GetProperty("changedFields")[0].GetString() == "isActive");

        var coll = received.Single(r => r.Event == "catalog.collection.created").Data;
        coll.GetProperty("collectionId").GetString().ShouldBe(collection);
        coll.GetProperty("slug").GetString().ShouldBe("dia-das-maes");
        var membership = received.Where(r => r.Event == "catalog.collection.membership-changed").Select(r => r.Data).ToList();
        var replaced = membership.Single(m => m.TryGetProperty("productIds", out _));
        replaced.GetProperty("productIds").EnumerateArray().Select(p => p.GetString()).ShouldBe([product]);
        var removed = membership.Single(m => m.TryGetProperty("removedProductId", out _));
        removed.GetProperty("collectionId").GetString().ShouldBe(collection);
        removed.GetProperty("removedProductId").GetString().ShouldBe(product);
    }

    [Fact]
    public async Task Stock_movements_and_delivery_slots_publish_balance_and_slot_events()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await SubscribeAsync(store, url,
            "inventory.balance.changed", "delivery.slot.capacity-changed", "delivery.blackout.created", "delivery.slot.reserved", "delivery.slot.released");

        var product = await store.ProductAsync(stock: 7);
        (await store.Admin.PostAsJsonAsync("/api/v1/delivery-zones", new { name = "Centro", zipStart = "01000-000", zipEnd = "01999-999", fee = 1_000 })).IsSuccessStatusCode.ShouldBeTrue();
        (await store.Admin.PostAsJsonAsync("/api/v1/delivery-capacity", new { kind = "date", date = DeliveryDay, window = "tarde", capacity = 3 })).IsSuccessStatusCode.ShouldBeTrue();
        (await store.Admin.PostAsJsonAsync("/api/v1/delivery-capacity", new { kind = "blackout", date = DateTime.UtcNow.AddDays(9).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) })).IsSuccessStatusCode.ShouldBeTrue();

        var placed = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Cliente Teste",
            customerPhone = "(11) 99999-0000",
            customerEmail = "cliente@teste.com.br",
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "entrega",
            address = new { recipientName = "Mãe", street = "Rua das Flores", number = "10", neighborhood = "Centro", city = "São Paulo", state = "SP", zipCode = "01310-100" },
            deliveryDate = DeliveryDay,
            deliveryTimeWindow = "tarde",
        });
        placed.StatusCode.ShouldBe(HttpStatusCode.Created, await placed.Content.ReadAsStringAsync());
        string orderId;
        using (var body = await placed.ReadJsonAsync())
        {
            orderId = body.Data().GetProperty("order").GetProperty("id").GetString()!;
        }

        var cancelled = await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "cancelado" });
        cancelled.StatusCode.ShouldBe(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync());
        await DrainAsync();

        var received = Received(url);
        var opening = received.First(r => r.Event == "inventory.balance.changed").Data;
        opening.GetProperty("inventoryItemId").GetString().ShouldBe(product);
        opening.GetProperty("productId").GetString().ShouldBe(product);
        opening.GetProperty("locationId").GetString().ShouldBe("default");
        opening.GetProperty("delta").GetInt32().ShouldBe(7);
        opening.GetProperty("onHand").GetInt32().ShouldBe(7);
        opening.GetProperty("movementId").GetString().ShouldNotBeNullOrEmpty();

        var rule = received.Single(r => r.Event == "delivery.slot.capacity-changed").Data;
        rule.GetProperty("kind").GetString().ShouldBe("date");
        rule.GetProperty("date").GetString().ShouldBe(DeliveryDay);
        rule.GetProperty("window").GetString().ShouldBe("tarde");
        rule.GetProperty("capacity").GetInt32().ShouldBe(3);
        received.Single(r => r.Event == "delivery.blackout.created").Data.GetProperty("kind").GetString().ShouldBe("blackout");

        var reserved = received.Single(r => r.Event == "delivery.slot.reserved").Data;
        reserved.GetProperty("orderId").GetString().ShouldBe(orderId);
        reserved.GetProperty("date").GetString().ShouldBe(DeliveryDay);
        reserved.GetProperty("window").GetString().ShouldBe("tarde");
        reserved.GetProperty("capacity").GetInt32().ShouldBe(3);
        reserved.GetProperty("reserved").GetInt32().ShouldBe(1);
        var released = received.Single(r => r.Event == "delivery.slot.released").Data;
        released.GetProperty("orderId").GetString().ShouldBe(orderId);
        released.GetProperty("reserved").GetInt32().ShouldBe(0);
    }
}
