using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Ganchos do pedido: o checkout cria a execução e os jobs de montagem; mudar o status do pedido move a execução.</summary>
[Collection(ApiCollection.Name)]
public sealed class OrderHooksTests(FlorunaApiFactory factory)
{
    private static async Task<JsonElement?> FulfillmentOfAsync(StoreKit store, string orderId, HttpClient? client = null)
    {
        using var list = await store.GetJsonAsync("/api/v1/fulfillments", client);
        var match = list.Data().GetProperty("fulfillments").EnumerateArray().Where(f => f.GetProperty("orderId").GetString() == orderId).ToList();
        return match.Count == 0 ? null : match.Single().Clone();
    }

    private static Task<HttpResponseMessage> StatusAsync(StoreKit store, string order, string status) =>
        store.Admin.PatchAsJsonAsync($"/api/v1/orders/{order}/status", new { status });

    [Fact]
    public async Task A_placed_order_gets_its_execution_with_lines_and_promise()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync();
        var (pickup, _) = await store.PlaceAsync(product, quantity: 2);

        var f = (await FulfillmentOfAsync(store, pickup)).ShouldNotBeNull();
        f.GetProperty("method").GetString().ShouldBe("retirada");
        f.GetProperty("state").GetString().ShouldBe("unassigned");
        var line = f.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem();
        line.GetProperty("productId").GetString().ShouldBe(product);
        line.GetProperty("quantity").GetInt32().ShouldBe(2);

        var delivery = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Maria Compradora",
            customerPhone = "11999990000",
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "entrega",
            deliveryDate = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd"),
            deliveryTimeWindow = "tarde",
            address = new { recipientName = "Ana", street = "Rua A", number = "10", neighborhood = "Centro", city = "SP", state = "SP", zipCode = "01001-000" },
        });
        delivery.StatusCode.ShouldBe(HttpStatusCode.Created, await delivery.Content.ReadAsStringAsync());
        using var body = await delivery.ReadJsonAsync();
        var deliveryId = body.Data().GetProperty("order").GetProperty("id").GetString()!;
        var feeOfOrder = body.Data().GetProperty("order").GetProperty("deliveryFee").GetInt64();

        var d = (await FulfillmentOfAsync(store, deliveryId)).ShouldNotBeNull();
        d.GetProperty("method").GetString().ShouldBe("entrega");
        d.GetProperty("promise").GetProperty("window").GetString().ShouldBe("tarde");
        d.GetProperty("promise").GetProperty("fee").GetInt64().ShouldBe(feeOfOrder);
        d.GetProperty("promise").GetProperty("date").GetString().ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Replaying_the_checkout_does_not_duplicate_the_execution_and_other_stores_do_not_see_it()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync();
        var payload = new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = "Maria",
            customerPhone = "11999990000",
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "retirada",
        };

        string[] ids = [.. await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", payload);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            using var body = await response.ReadJsonAsync();
            return body.Data().GetProperty("order").GetProperty("id").GetString()!;
        }))];
        ids.Distinct().Count().ShouldBe(1);

        using (var list = await store.GetJsonAsync("/api/v1/fulfillments"))
        {
            list.Data().GetProperty("fulfillments").EnumerateArray().Count(f => f.GetProperty("orderId").GetString() == ids[0]).ShouldBe(1);
        }

        (await FulfillmentOfAsync(other, ids[0])).ShouldBeNull();
    }

    [Fact]
    public async Task Moving_the_order_moves_the_execution_and_replays_are_harmless()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (order, _) = await store.PlaceAsync(await store.ProductAsync());

        (await StatusAsync(store, order, "confirmado")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FulfillmentOfAsync(store, order))!.Value.GetProperty("state").GetString().ShouldBe("unassigned"); // confirmar não mexe na execução

        (await StatusAsync(store, order, "em_preparo")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var scheduled = (await FulfillmentOfAsync(store, order))!.Value;
        scheduled.GetProperty("state").GetString().ShouldBe("scheduled");
        var version = scheduled.GetProperty("version").GetInt32();

        (await StatusAsync(store, order, "em_preparo")).StatusCode.ShouldBe(HttpStatusCode.Conflict); // o pedido não repete o estado
        (await FulfillmentOfAsync(store, order))!.Value.GetProperty("version").GetInt32().ShouldBe(version);

        // Retirada não vira "em entrega" na execução; entregue encerra.
        (await StatusAsync(store, order, "em_entrega")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FulfillmentOfAsync(store, order))!.Value.GetProperty("state").GetString().ShouldBe("scheduled");
        (await StatusAsync(store, order, "entregue")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FulfillmentOfAsync(store, order))!.Value.GetProperty("state").GetString().ShouldBe("delivered");
    }

    [Fact]
    public async Task Cancelling_the_order_cancels_the_execution()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (order, _) = await store.PlaceAsync(await store.ProductAsync());
        (await StatusAsync(store, order, "cancelado")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await FulfillmentOfAsync(store, order))!.Value.GetProperty("state").GetString().ShouldBe("cancelled");
    }

    [Fact]
    public async Task With_the_queue_on_each_composed_item_becomes_one_frozen_assembly_job_and_a_replay_adds_none()
    {
        var store = await StoreKit.CreateAsync(factory);
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { assemblyQueueEnabled = true })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var rose = await store.MaterialAsync(stock: 100);
        var (composed, variantId) = await ProductWithVariantAsync(store);
        var plain = await store.ProductAsync();
        await PublishAsync(store, variantId, rose, quantity: 12);

        var payload = new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = "Maria",
            customerPhone = "11999990000",
            items = new object[] { new { productId = plain, quantity = 1 }, new { productId = composed, quantity = 2, variantLabel = "Médio" } },
            deliveryMethod = "retirada",
            deliveryDate = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd"),
        };
        var first = await store.Shopper.PostAsJsonAsync("/api/v1/orders", payload);
        first.StatusCode.ShouldBe(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        using var body = await first.ReadJsonAsync();
        var order = body.Data().GetProperty("order").GetProperty("id").GetString()!;
        (await store.Shopper.PostAsJsonAsync("/api/v1/orders", payload)).StatusCode.ShouldBe(HttpStatusCode.Created);

        using var jobs = await store.GetJsonAsync("/api/v1/assembly-jobs");
        var job = jobs.Data().GetProperty("assemblyJobs").EnumerateArray().Where(j => j.GetProperty("orderId").GetString() == order).ShouldHaveSingleItem();
        job.GetProperty("orderItemIndex").GetInt32().ShouldBe(1); // só o item composto
        job.GetProperty("quantity").GetInt32().ShouldBe(2);
        job.GetProperty("state").GetString().ShouldBe("planned");
        job.GetProperty("compositionVersion").GetInt32().ShouldBe(1);
        job.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem().GetProperty("inventoryItemId").GetString().ShouldBe(rose.ToString());
        job.GetProperty("dueDate").GetString().ShouldBe(DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd"));
        (await FulfillmentOfAsync(store, order)).ShouldNotBeNull();
    }

    [Fact]
    public async Task With_the_queue_off_or_without_a_recipe_no_job_is_planned()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 100);
        var (composed, variantId) = await ProductWithVariantAsync(store);
        await PublishAsync(store, variantId, rose, quantity: 1);

        var off = await PlaceComposedAsync(store, composed);
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { assemblyQueueEnabled = true })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (noRecipe, _) = await ProductWithVariantAsync(store);
        var on = await PlaceComposedAsync(store, noRecipe);

        using var jobs = await store.GetJsonAsync("/api/v1/assembly-jobs");
        jobs.Data().GetProperty("assemblyJobs").EnumerateArray()
            .Count(j => j.GetProperty("orderId").GetString() == off || j.GetProperty("orderId").GetString() == on).ShouldBe(0);
    }

    private static async Task<string> PlaceComposedAsync(StoreKit store, string productId)
    {
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Maria",
            customerPhone = "11999990000",
            items = new[] { new { productId, quantity = 1, variantLabel = "Médio" } },
            deliveryMethod = "retirada",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("order").GetProperty("id").GetString()!;
    }

    private static async Task<(string ProductId, string VariantId)> ProductWithVariantAsync(StoreKit store)
    {
        var response = await store.Admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Buquê {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 12_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 20,
            isActive = true,
            isFeatured = false,
            variants = new[] { new { label = "Médio", price = 12_000 } },
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var product = body.Data().GetProperty("product");
        return (product.GetProperty("id").GetString()!, product.GetProperty("variants")[0].GetProperty("id").GetString()!);
    }

    private static async Task PublishAsync(StoreKit store, string variantId, Guid material, decimal quantity)
    {
        var created = await store.Admin.PostAsJsonAsync("/api/v1/compositions", new
        {
            variantId,
            lines = new[] { new { inventoryItemId = material, quantity, unit = "stem", expectedWastePercent = 5, required = true, flexibleGroup = (string?)null } },
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var body = await created.ReadJsonAsync();
        var id = body.Data().GetProperty("composition").GetProperty("id").GetString();
        var published = await store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 1 });
        published.StatusCode.ShouldBe(HttpStatusCode.Created, await published.Content.ReadAsStringAsync());
    }
}
