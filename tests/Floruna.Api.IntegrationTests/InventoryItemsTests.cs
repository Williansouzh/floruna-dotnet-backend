using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Itens de inventário (<c>/inventory-items</c>) e cutover da fonte de estoque (<c>/inventory-source</c>).</summary>
[Collection(ApiCollection.Name)]
public sealed class InventoryItemsTests(FlorunaApiFactory factory)
{
    private static async Task<string> CreateAsync(StoreKit store, string type = "material", string code = "rosa-1", object? extra = null)
    {
        var response = await store.Admin.PostAsJsonAsync("/api/v1/inventory-items", new { code, name = "Rosa vermelha", type, unit = "stem", defaultShelfLifeDays = 7 });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("inventoryItem").GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Creating_lists_and_updating_an_item_follow_the_nest_contract()
    {
        var store = await StoreKit.CreateAsync(factory);

        var created = await store.Admin.PostAsJsonAsync("/api/v1/inventory-items", new { code = "rosa-1", name = "Rosa vermelha", type = "material", unit = "stem", defaultShelfLifeDays = 7 });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var createdBody = await created.ReadJsonAsync();
        var item = createdBody.Data().GetProperty("inventoryItem");
        var id = item.GetProperty("id").GetString()!;
        item.GetProperty("code").GetString().ShouldBe("ROSA-1");
        item.GetProperty("lotTracked").GetBoolean().ShouldBeTrue();
        item.GetProperty("defaultShelfLifeDays").GetInt32().ShouldBe(7);
        item.GetProperty("isActive").GetBoolean().ShouldBeTrue();
        item.TryGetProperty("tenantId", out _).ShouldBeFalse();

        // Duplicado na mesma loja: 400 (como no Nest).
        var duplicate = await store.Admin.PostAsJsonAsync("/api/v1/inventory-items", new { code = "ROSA-1", name = "Outra", type = "material", unit = "stem" });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await store.Admin.PostAsJsonAsync("/api/v1/inventory-items", new { code = "fita", name = "Fita de cetim", type = "material", unit = "meter" });
        using (var list = await store.GetJsonAsync("/api/v1/inventory-items?search=fita&unit=meter&onlyActive=true"))
        {
            list.Data().GetProperty("inventoryItems").GetArrayLength().ShouldBe(1);
            list.Data().GetProperty("total").GetInt32().ShouldBe(1);
            list.Data().GetProperty("pages").GetInt32().ShouldBe(1);
        }

        using (var all = await store.GetJsonAsync("/api/v1/inventory-items?limit=1&page=2"))
        {
            all.Data().GetProperty("inventoryItems")[0].GetProperty("name").GetString().ShouldBe("Rosa vermelha"); // ordem por nome
            all.Data().GetProperty("total").GetInt32().ShouldBe(2);
            all.Data().GetProperty("pages").GetInt32().ShouldBe(2);
        }

        var patched = await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{id}", new { name = "Rosa branca", defaultShelfLifeDays = (int?)null });
        patched.StatusCode.ShouldBe(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
        using var patchedBody = await patched.ReadJsonAsync();
        var updated = patchedBody.Data().GetProperty("inventoryItem");
        updated.GetProperty("name").GetString().ShouldBe("Rosa branca");
        updated.GetProperty("defaultShelfLifeDays").ValueKind.ShouldBe(JsonValueKind.Null);
        updated.GetProperty("code").GetString().ShouldBe("ROSA-1");

        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{id}", new { lotTracked = false, defaultShelfLifeDays = 3 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{id}", new { code = "FITA" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{Guid.NewGuid()}", new { name = "Qualquer" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PatchAsJsonAsync("/api/v1/inventory-items/abc", new { name = "Qualquer" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invalid_bodies_are_rejected_with_the_validation_envelope()
    {
        var store = await StoreKit.CreateAsync(factory);

        foreach (var body in new object[]
        {
            new { code = "tem espaço", name = "Rosa", type = "material", unit = "stem" },
            new { code = "ok", name = "R", type = "material", unit = "stem" },
            new { code = "ok", name = "Rosa", type = "outro", unit = "stem" },
            new { code = "ok", name = "Rosa", type = "material", unit = "kg" },
            new { code = "ok", name = "Rosa", type = "material", unit = "stem", defaultShelfLifeDays = 9999 },
        })
        {
            var response = await store.Admin.PostAsJsonAsync("/api/v1/inventory-items", body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
            using var error = await response.ReadJsonAsync();
            error.RootElement.GetProperty("error").GetProperty("code").GetString().ShouldBe("VALIDATION_ERROR");
        }

        (await store.Admin.GetAsync("/api/v1/inventory-items?type=outro")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_variant_links_to_a_finished_good_and_the_item_then_cannot_be_disabled()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (productId, variantId) = await store.ProductWithVariantAsync();
        var finished = await CreateAsync(store, "finished_good", "buque-p");
        var material = await CreateAsync(store, "material", "rosa-x");
        var link = $"/api/v1/inventory-items/variants/{variantId}/link";

        using (var empty = await store.GetJsonAsync(link))
        {
            empty.Data().GetProperty("variantInventoryLink").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        (await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = material })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = Guid.NewGuid() })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = "xyz" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/inventory-items/variants/var_000000000000000000000000/link", new { inventoryItemId = finished })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var put = await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = finished });
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        using var putBody = await put.ReadJsonAsync();
        var linked = putBody.Data().GetProperty("variantInventoryLink");
        linked.GetProperty("variantId").GetString().ShouldBe(variantId);
        linked.GetProperty("productId").GetString().ShouldBe(productId);
        linked.GetProperty("inventoryItemId").GetString().ShouldBe(finished);
        linked.GetProperty("isActive").GetBoolean().ShouldBeTrue();

        // Idempotente: o mesmo item devolve o mesmo vínculo.
        using (var again = await (await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = finished })).ReadJsonAsync())
        {
            again.Data().GetProperty("variantInventoryLink").GetProperty("id").GetString().ShouldBe(linked.GetProperty("id").GetString());
        }

        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{finished}", new { isActive = false })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{finished}", new { type = "material" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Religar a outro item troca o vínculo (uma linha por variação) e libera o antigo.
        var other = await CreateAsync(store, "finished_good", "buque-g");
        using (var relinked = await (await store.Admin.PutAsJsonAsync(link, new { inventoryItemId = other })).ReadJsonAsync())
        {
            relinked.Data().GetProperty("variantInventoryLink").GetProperty("id").GetString().ShouldBe(linked.GetProperty("id").GetString());
            relinked.Data().GetProperty("variantInventoryLink").GetProperty("inventoryItemId").GetString().ShouldBe(other);
        }

        (await store.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{finished}", new { isActive = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_balance_is_the_sum_of_the_lots_and_never_diverges()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 12);

        using var body = await store.GetJsonAsync($"/api/v1/inventory-items/{rose}/balance");

        var balance = body.Data().GetProperty("stockBalance");
        balance.GetProperty("inventoryItemId").GetString().ShouldBe(rose.ToString());
        balance.GetProperty("onHand").GetInt32().ShouldBe(12);
        balance.GetProperty("reserved").GetInt32().ShouldBe(0);
        balance.GetProperty("available").GetInt32().ShouldBe(12);
        body.Data().GetProperty("ledgerOnHand").GetInt32().ShouldBe(12);
        body.Data().GetProperty("divergence").GetInt32().ShouldBe(0);
        (await store.Admin.GetAsync($"/api/v1/inventory-items/{Guid.NewGuid()}/balance")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task One_store_never_sees_or_touches_the_items_of_another()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var id = await CreateAsync(store, "finished_good", "isolado");
        var (_, foreignVariant) = await other.ProductWithVariantAsync();

        // O mesmo código é livre em outra loja.
        await CreateAsync(other, "material", "isolado");

        using (var list = await other.GetJsonAsync("/api/v1/inventory-items"))
        {
            list.Data().GetProperty("total").GetInt32().ShouldBe(1);
            list.Data().GetProperty("inventoryItems")[0].GetProperty("id").GetString().ShouldNotBe(id);
        }

        (await other.Admin.PatchAsJsonAsync($"/api/v1/inventory-items/{id}", new { name = "Invasor" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.GetAsync($"/api/v1/inventory-items/{id}/balance")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PutAsJsonAsync($"/api/v1/inventory-items/variants/{foreignVariant}/link", new { inventoryItemId = id })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PutAsJsonAsync($"/api/v1/inventory-items/variants/{foreignVariant}/link", new { inventoryItemId = id })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Only_administrators_reach_the_items_and_the_source_needs_the_inventory_capability()
    {
        var store = await StoreKit.CreateAsync(factory);
        var id = await CreateAsync(store);

        (await store.Shopper.GetAsync("/api/v1/inventory-items")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await store.Shopper.GetAsync("/api/v1/inventory-source")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email = $"c{Guid.NewGuid():N}@example.com", password = TestApi.StrongPassword });
        using var customerBody = await register.ReadJsonAsync();
        var customer = factory.ForStore(store.Slug, customerBody.Data().GetProperty("accessToken").GetString()!);
        (await customer.GetAsync("/api/v1/inventory-items")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.PostAsJsonAsync("/api/v1/inventory-items", new { code = "x", name = "Rosa", type = "material", unit = "stem" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.GetAsync($"/api/v1/inventory-items/{id}/balance")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.GetAsync("/api/v1/inventory-source")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        async Task<(HttpClient Client, string Id)> StaffAsync(string role)
        {
            var email = $"u{Guid.NewGuid():N}@loja.com.br";
            var created = await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Equipe", email, password = TestApi.StrongPassword, role });
            using var body = await created.ReadJsonAsync();
            created.StatusCode.ShouldBe(HttpStatusCode.Created);
            return (factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, email)), body.Data().GetProperty("id").GetString()!);
        }

        var (cashier, _) = await StaffAsync("caixa");
        (await cashier.GetAsync("/api/v1/inventory-items")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await cashier.GetAsync("/api/v1/inventory-source")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Gerente lê os itens (papel administrativo, sem capability no Nest) e opera o cutover até perder a capability.
        var (manager, managerId) = await StaffAsync("gerente");
        (await manager.GetAsync("/api/v1/inventory-items")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync("/api/v1/inventory-source")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "inventory.manage", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync("/api/v1/inventory-source")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync("/api/v1/inventory-source/availability")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PutAsJsonAsync("/api/v1/inventory-source", new { source = "product" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync("/api/v1/inventory-items")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_cutover_is_blocked_until_a_clean_reconciliation_and_going_back_is_always_allowed()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 5);

        using (var start = await store.GetJsonAsync("/api/v1/inventory-source"))
        {
            start.Data().GetProperty("source").GetString().ShouldBe("product");
            start.Data().GetProperty("ready").GetBoolean().ShouldBeFalse();
            start.Data().GetProperty("lastRunAt").ValueKind.ShouldBe(JsonValueKind.Null);
            start.Data().GetProperty("blockers")[0].GetString().ShouldBe("Nenhuma conferência de estoque concluída.");
            start.Data().GetProperty("productsWithoutBalance").GetInt32().ShouldBe(0);
        }

        var blocked = await store.Admin.PutAsJsonAsync("/api/v1/inventory-source", new { source = "balance" });
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await store.Admin.PutAsJsonAsync("/api/v1/inventory-source", new { source = "outra" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var switched = await store.Admin.PutAsJsonAsync("/api/v1/inventory-source", new { source = "balance" });
        switched.StatusCode.ShouldBe(HttpStatusCode.OK, await switched.Content.ReadAsStringAsync());
        using (var body = await switched.ReadJsonAsync())
        {
            body.Data().GetProperty("source").GetString().ShouldBe("balance");
            body.Data().GetProperty("ready").GetBoolean().ShouldBeTrue();
            body.Data().GetProperty("blockers").GetArrayLength().ShouldBe(0);
            body.Data().GetProperty("lastRunAt").ValueKind.ShouldBe(JsonValueKind.String);
        }

        using (var settings = await store.GetJsonAsync("/api/v1/settings/admin"))
        {
            settings.Data().GetProperty("settings").GetProperty("inventorySourceOfTruth").GetString().ShouldBe("balance");
        }

        using (var availability = await store.GetJsonAsync($"/api/v1/inventory-source/availability?productIds={product},nao-e-id,{Guid.NewGuid()}"))
        {
            var rows = availability.Data().GetProperty("availability");
            rows.GetArrayLength().ShouldBe(1);
            rows[0].GetProperty("productId").GetString().ShouldBe(product);
            rows[0].GetProperty("onHand").GetInt32().ShouldBe(5);
            rows[0].GetProperty("available").GetInt32().ShouldBe(5);
            rows[0].GetProperty("source").GetString().ShouldBe("balance");
        }

        // Voltar nunca é bloqueado, mesmo com uma divergência aberta.
        await SqlAsync($"UPDATE stock_items SET on_hand = on_hand + 3 WHERE product_id = {Guid.Parse(product)}");
        (await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        using (var dirty = await store.GetJsonAsync("/api/v1/inventory-source"))
        {
            dirty.Data().GetProperty("ready").GetBoolean().ShouldBeFalse();
            dirty.Data().GetProperty("legacyDivergences").GetInt32().ShouldBe(2);
        }

        var back = await store.Admin.PutAsJsonAsync("/api/v1/inventory-source", new { source = "product" });
        back.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var backBody = await back.ReadJsonAsync();
        backBody.Data().GetProperty("source").GetString().ShouldBe("product");
    }

    [Fact]
    public async Task The_source_of_one_store_does_not_leak_to_another()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 4);
        (await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await store.Admin.PutAsJsonAsync("/api/v1/inventory-source", new { source = "balance" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (var foreign = await other.GetJsonAsync("/api/v1/inventory-source"))
        {
            foreign.Data().GetProperty("source").GetString().ShouldBe("product");
            foreign.Data().GetProperty("lastRunAt").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        using var availability = await other.GetJsonAsync($"/api/v1/inventory-source/availability?productIds={product}");
        availability.Data().GetProperty("availability").GetArrayLength().ShouldBe(0);
    }

    private async Task SqlAsync(FormattableString sql)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database.ExecuteSqlAsync(sql);
    }
}
