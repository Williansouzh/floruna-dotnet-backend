using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Inventory;

namespace Floruna.Api.IntegrationTests;

/// <summary>Composições: receita por variação com rascunho, versão publicada congelada e revisão otimista.</summary>
[Collection(ApiCollection.Name)]
public sealed class CompositionTests(FlorunaApiFactory factory)
{
    private static object Line(Guid item, decimal quantity = 12, string unit = "stem", object? extra = null) =>
        new { inventoryItemId = item, quantity, unit, expectedWastePercent = 5, required = true, flexibleGroup = (string?)null };

    [Fact]
    public async Task A_composition_goes_from_draft_to_published_and_back_to_a_finished_good()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var ribbon = await store.MaterialAsync(unit: "meter");
        var (productId, variantId) = await store.ProductWithVariantAsync();

        var created = await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var createdBody = await created.ReadJsonAsync();
        var composition = createdBody.Data().GetProperty("composition");
        var id = composition.GetProperty("id").GetString()!;
        composition.GetProperty("variantId").GetString().ShouldBe(variantId);
        composition.GetProperty("productId").GetString().ShouldBe(productId);
        composition.GetProperty("status").GetString().ShouldBe("active");
        composition.GetProperty("revision").GetInt32().ShouldBe(1);
        composition.GetProperty("publishedVersionId").ValueKind.ShouldBe(JsonValueKind.Null);
        composition.TryGetProperty("tenantId", out _).ShouldBeFalse();
        var draft = createdBody.Data().GetProperty("draftVersion");
        draft.GetProperty("version").GetInt32().ShouldBe(1);
        draft.GetProperty("state").GetString().ShouldBe("draft");
        draft.GetProperty("lines")[0].GetProperty("unit").GetString().ShouldBe("stem");
        draft.GetProperty("lines")[0].GetProperty("flexibleGroup").ValueKind.ShouldBe(JsonValueKind.Null);

        // Rascunho ainda não vale como receita vigente.
        (await store.Admin.GetAsync($"/api/v1/compositions/variants/{variantId}/published")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var edited = await store.Admin.PatchAsJsonAsync($"/api/v1/compositions/{id}", new { expectedRevision = 1, lines = new[] { Line(rose, 20), Line(ribbon, 2, "meter") } });
        edited.StatusCode.ShouldBe(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());
        using (var editedBody = await edited.ReadJsonAsync())
        {
            editedBody.Data().GetProperty("composition").GetProperty("revision").GetInt32().ShouldBe(2);
            editedBody.Data().GetProperty("draftVersion").GetProperty("lines").GetArrayLength().ShouldBe(2);
        }

        var published = await store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 2 });
        published.StatusCode.ShouldBe(HttpStatusCode.Created, await published.Content.ReadAsStringAsync());
        using (var publishedBody = await published.ReadJsonAsync())
        {
            var data = publishedBody.Data();
            data.GetProperty("composition").GetProperty("revision").GetInt32().ShouldBe(3);
            data.GetProperty("publishedVersion").GetProperty("state").GetString().ShouldBe("published");
            data.GetProperty("publishedVersion").GetProperty("version").GetInt32().ShouldBe(1);
            data.GetProperty("publishedVersion").GetProperty("publishedAt").ValueKind.ShouldBe(JsonValueKind.String);
            data.GetProperty("draftVersion").GetProperty("version").GetInt32().ShouldBe(2);
            data.GetProperty("draftVersion").GetProperty("lines").GetArrayLength().ShouldBe(2);
        }

        using (var view = await store.GetJsonAsync($"/api/v1/compositions/{id}"))
        {
            view.Data().GetProperty("draftVersion").GetProperty("version").GetInt32().ShouldBe(2);
            view.Data().GetProperty("publishedVersion").GetProperty("version").GetInt32().ShouldBe(1);
        }

        using (var byVariant = await store.GetJsonAsync($"/api/v1/compositions/variants/{variantId}/published"))
        {
            byVariant.Data().GetProperty("composition").GetProperty("id").GetString().ShouldBe(id);
            byVariant.Data().GetProperty("publishedVersion").GetProperty("lines").GetArrayLength().ShouldBe(2);
        }

        (await VariantPolicyAsync(store, productId)).ShouldBe("composition");

        var archived = await store.Admin.PatchAsJsonAsync($"/api/v1/compositions/{id}", new { expectedRevision = 3, archive = true });
        archived.StatusCode.ShouldBe(HttpStatusCode.OK, await archived.Content.ReadAsStringAsync());
        using (var archivedBody = await archived.ReadJsonAsync())
        {
            archivedBody.Data().GetProperty("composition").GetProperty("status").GetString().ShouldBe("archived");
            archivedBody.Data().TryGetProperty("draftVersion", out _).ShouldBeFalse();
        }

        (await VariantPolicyAsync(store, productId)).ShouldBe("finished_good");
        (await store.Admin.GetAsync($"/api/v1/compositions/variants/{variantId}/published")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 4 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_list_is_paginated_most_recently_updated_first()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var (_, variantId) = await store.ProductWithVariantAsync();
            using var body = await (await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } })).ReadJsonAsync();
            ids.Add(body.Data().GetProperty("composition").GetProperty("id").GetString()!);
        }

        using var page = await store.GetJsonAsync("/api/v1/compositions?page=1&limit=2");
        page.Data().GetProperty("total").GetInt32().ShouldBe(3);
        page.Data().GetProperty("pages").GetInt32().ShouldBe(2);
        page.Data().GetProperty("limit").GetInt32().ShouldBe(2);
        page.Data().GetProperty("compositions").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ShouldBe([ids[2], ids[1]]);
    }

    [Fact]
    public async Task Invalid_recipes_and_stale_revisions_are_refused_with_the_error_envelope()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var (_, variantId) = await store.ProductWithVariantAsync();
        var admin = store.Admin;

        async Task<(HttpStatusCode Status, string Code)> PostAsync(object body)
        {
            var response = await admin.PostAsJsonAsync("/api/v1/compositions", body);
            using var json = await response.ReadJsonAsync();
            return (response.StatusCode, json.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString()! : "");
        }

        (await PostAsync(new { variantId = "var_xx", lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId, lines = Array.Empty<object>() })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId, lines = new[] { Line(rose, 0) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId, lines = new[] { Line(rose, 1.2345m) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId, lines = new[] { Line(rose, 1, "kg") } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId = "var_000000000000000000000000", lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.NotFound, "NOT_FOUND"));
        (await PostAsync(new { variantId, lines = new[] { Line(Guid.NewGuid()) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PostAsync(new { variantId, lines = new[] { Line(rose, 1, "unit") } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR")); // unidade difere da do item
        var finished = await store.MaterialAsync(type: InventoryItemTypes.FinishedGood);
        (await PostAsync(new { variantId, lines = new[] { Line(finished) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR")); // sem composição aninhada
        var inactive = await store.MaterialAsync(active: false);
        (await PostAsync(new { variantId, lines = new[] { Line(inactive) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));

        (await PostAsync(new { variantId, lines = new[] { Line(rose) } })).Status.ShouldBe(HttpStatusCode.Created);
        (await PostAsync(new { variantId, lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.Conflict, "CONFLICT")); // uma composição por variação

        using var list = await store.GetJsonAsync("/api/v1/compositions");
        var id = list.Data().GetProperty("compositions")[0].GetProperty("id").GetString()!;

        async Task<(HttpStatusCode Status, string Code)> PatchAsync(object body)
        {
            var response = await admin.PatchAsJsonAsync($"/api/v1/compositions/{id}", body);
            using var json = await response.ReadJsonAsync();
            return (response.StatusCode, json.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString()! : "");
        }

        (await PatchAsync(new { expectedRevision = 1 })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR")); // nem linhas nem arquivar
        (await PatchAsync(new { expectedRevision = 1, archive = true, lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR"));
        (await PatchAsync(new { lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.BadRequest, "VALIDATION_ERROR")); // revisão obrigatória
        (await PatchAsync(new { expectedRevision = 7, lines = new[] { Line(rose) } })).ShouldBe((HttpStatusCode.Conflict, "CONFLICT")); // revisão velha
        (await admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 7 })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.GetAsync($"/api/v1/compositions/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Concurrent_publishes_with_the_same_revision_let_only_one_win()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var (_, variantId) = await store.ProductWithVariantAsync();
        using var created = await (await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } })).ReadJsonAsync();
        var id = created.Data().GetProperty("composition").GetProperty("id").GetString()!;

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 1 })));

        results.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        results.Count(r => r.StatusCode == HttpStatusCode.Conflict).ShouldBe(3);
    }

    [Fact]
    public async Task A_composition_cannot_be_published_empty_or_with_a_deactivated_material()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var (_, variantId) = await store.ProductWithVariantAsync();
        using var created = await (await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } })).ReadJsonAsync();
        var id = created.Data().GetProperty("composition").GetProperty("id").GetString()!;

        await store.SeedAsync(async (db, _) =>
        {
            var item = await db.InventoryItems.FindAsync(rose);
            item!.Deactivate(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });

        var response = await store.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 1 });
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest); // o material foi desativado depois da última edição
    }

    [Fact]
    public async Task Compositions_belong_to_the_store()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var (_, variantId) = await store.ProductWithVariantAsync();
        using var created = await (await store.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } })).ReadJsonAsync();
        var id = created.Data().GetProperty("composition").GetProperty("id").GetString()!;

        var other = await StoreKit.CreateAsync(factory);
        (await other.Admin.GetAsync($"/api/v1/compositions/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.GetAsync($"/api/v1/compositions/variants/{variantId}/published")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PatchAsJsonAsync($"/api/v1/compositions/{id}", new { expectedRevision = 1, archive = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PostAsJsonAsync($"/api/v1/compositions/{id}/publish", new { expectedRevision = 1 })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var foreign = await other.GetJsonAsync("/api/v1/compositions"))
        {
            foreign.Data().GetProperty("total").GetInt32().ShouldBe(0);
        }

        // Variação e material da outra loja não existem para esta.
        (await other.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId, lines = new[] { Line(rose) } })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var (_, ownVariant) = await other.ProductWithVariantAsync();
        (await other.Admin.PostAsJsonAsync("/api/v1/compositions", new { variantId = ownVariant, lines = new[] { Line(rose) } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Only_store_admins_reach_compositions()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync();
        var (_, variantId) = await store.ProductWithVariantAsync();
        var body = new { variantId, lines = new[] { Line(rose) } };

        (await store.Shopper.GetAsync("/api/v1/compositions")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await store.Shopper.PostAsJsonAsync("/api/v1/compositions", body)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var customerToken = await RegisterCustomerAsync(store);
        var customer = factory.ForStore(store.Slug, customerToken);
        (await customer.GetAsync("/api/v1/compositions")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.PostAsJsonAsync("/api/v1/compositions", body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.GetAsync($"/api/v1/compositions/variants/{variantId}/published")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var cashierEmail = $"c{Guid.NewGuid():N}@loja.com.br";
        (await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email = cashierEmail, password = TestApi.StrongPassword, role = "caixa" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        var cashier = factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, cashierEmail));
        (await cashier.GetAsync("/api/v1/compositions")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var managerEmail = $"g{Guid.NewGuid():N}@loja.com.br";
        (await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email = managerEmail, password = TestApi.StrongPassword, role = "gerente" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        var manager = factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, managerEmail));
        (await manager.GetAsync("/api/v1/compositions")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<string?> VariantPolicyAsync(StoreKit store, string productId)
    {
        using var products = await store.GetJsonAsync("/api/v1/products/manage?limit=100");
        var product = products.Data().GetProperty("products").EnumerateArray().Single(p => p.GetProperty("id").GetString() == productId);
        return product.GetProperty("variants")[0].GetProperty("productionPolicy").GetString();
    }

    private async Task<string> RegisterCustomerAsync(StoreKit store)
    {
        var email = $"cli{Guid.NewGuid():N}@example.com";
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email, password = TestApi.StrongPassword });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("accessToken").GetString()!;
    }
}
