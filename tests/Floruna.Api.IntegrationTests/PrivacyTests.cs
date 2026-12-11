using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Direitos do titular (LGPD): exportar e eliminar, sempre dentro da loja.</summary>
[Collection(ApiCollection.Name)]
public sealed class PrivacyTests(FlorunaApiFactory factory)
{
    private static async Task<string> PlaceAsync(HttpClient client, string product, string name, string phone, string? email)
    {
        var response = await client.PostAsJsonAsync("/api/v1/orders", new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = name,
            customerPhone = phone,
            customerEmail = email,
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "retirada",
            giftCard = new { message = "Parabéns!", from = "Eu", to = "Você" },
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("order").GetProperty("id").GetString()!;
    }

    private static async Task SettleAsync(StoreKit store, string orderId) =>
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "cancelado", expectedState = "pendente", idempotencyKey = $"x{orderId}" })).StatusCode.ShouldBe(HttpStatusCode.OK);

    private static async Task<(HttpClient Client, string Email)> RegisterCustomerAsync(FlorunaApiFactory factory, StoreKit store)
    {
        var email = $"c{Guid.NewGuid():N}@titular.com.br";
        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Titular Teste", email, password = "senha1234", phone = "11988887777" });
        register.StatusCode.ShouldBe(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());
        using var body = await register.ReadJsonAsync();
        return (factory.ForStore(store.Slug, body.Data().GetProperty("accessToken").GetString()), email);
    }

    private static async Task<string> RegisterEventAsync(StoreKit store, string name, string phone, string? email)
    {
        var created = await store.Admin.PostAsJsonAsync("/api/v1/events", new
        {
            title = $"Oficina {Guid.NewGuid():N}"[..20],
            shortDescription = "Aprenda a montar um arranjo de mesa",
            description = "Uma tarde inteira com flores da estação e café.",
            date = "2026-12-12T14:00",
            location = "Loja Centro",
            image = "https://cdn.test/oficina.webp",
            price = 15_000,
            capacity = 10,
            isActive = true,
        });
        using var body = await created.ReadJsonAsync();
        var id = body.Data().GetProperty("event").GetProperty("id").GetString()!;
        (await store.Shopper.PostAsJsonAsync($"/api/v1/events/{id}/registrations", new { name, phone, email })).StatusCode.ShouldBe(HttpStatusCode.Created);
        return id;
    }

    [Fact]
    public async Task Customer_exports_their_data_with_orders_and_registrations()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 10);
        var (customer, email) = await RegisterCustomerAsync(factory, store);
        var orderId = await PlaceAsync(customer, product, "Titular Teste", "11988887777", email);
        await PlaceAsync(store.Shopper, product, "Outra Pessoa", "11900000000", "outra@x.com.br");
        await RegisterEventAsync(store, "Titular Teste", "11988887777", email);

        var response = await customer.GetAsync("/api/v1/privacy/me/export");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("account").GetProperty("email").GetString().ShouldBe(email);
        data.GetProperty("account").GetProperty("name").GetString().ShouldBe("Titular Teste");
        var orders = data.GetProperty("orders").EnumerateArray().ToList();
        orders.Count.ShouldBe(1);
        orders[0].GetProperty("id").GetString().ShouldBe(orderId);
        orders[0].GetProperty("items")[0].GetProperty("quantity").GetInt32().ShouldBe(1);
        orders[0].GetProperty("giftCard").GetProperty("message").GetString().ShouldBe("Parabéns!");
        data.GetProperty("eventRegistrations").GetArrayLength().ShouldBe(1);
        data.GetProperty("generatedAt").GetString().ShouldNotBeNullOrEmpty();

        // A exportação fica na trilha de auditoria da loja.
        using var audit = await store.GetJsonAsync("/api/v1/audit?action=lgpd.export");
        audit.Data().GetProperty("items").EnumerateArray().Any(e => e.GetProperty("action").GetString() == "lgpd.export").ShouldBeTrue();
    }

    [Fact]
    public async Task Erasing_the_account_requires_the_password_and_settled_orders()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 10);
        var (customer, email) = await RegisterCustomerAsync(factory, store);
        var open = await PlaceAsync(customer, product, "Titular Teste", "11988887777", email);

        var wrong = await customer.PostAsJsonAsync("/api/v1/privacy/me/erase", new { password = "errada123" });
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await customer.PostAsJsonAsync("/api/v1/privacy/me/erase", new { password = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var blocked = await customer.PostAsJsonAsync("/api/v1/privacy/me/erase", new { password = "senha1234" });
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        using (var error = await blocked.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString()!.ShouldContain("pedido(s) em andamento");
        }

        await SettleAsync(store, open);
        await RegisterEventAsync(store, "Titular Teste", "11988887777", email);
        var erased = await customer.PostAsJsonAsync("/api/v1/privacy/me/erase", new { password = "senha1234" });
        erased.StatusCode.ShouldBe(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());
        using (var result = await erased.ReadJsonAsync())
        {
            result.Data().GetProperty("ordersAnonymized").GetInt32().ShouldBe(1);
            result.Data().GetProperty("registrationsDeleted").GetInt32().ShouldBe(1);
            result.Data().GetProperty("accountDeleted").GetBoolean().ShouldBeTrue();
        }

        // Pedido continua (registro financeiro) mas sem dados pessoais.
        using var order = await store.GetJsonAsync($"/api/v1/orders/{open}");
        var o = order.Data().GetProperty("order");
        o.GetProperty("customerName").GetString().ShouldBe("Titular removido (LGPD)");
        o.GetProperty("customerPhone").GetString().ShouldBe(string.Empty);
        o.GetProperty("customerEmail").ValueKind.ShouldBe(JsonValueKind.Null);
        o.GetProperty("customerId").ValueKind.ShouldBe(JsonValueKind.Null);
        o.GetProperty("giftCard").ValueKind.ShouldBe(JsonValueKind.Null);
        o.GetProperty("total").GetInt64().ShouldBeGreaterThan(0);

        // A conta sumiu: não entra mais.
        (await store.Shopper.PostAsJsonAsync("/api/v1/auth/login", new { email, password = "senha1234" })).StatusCode.ShouldNotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Owner_exports_and_erases_a_guest_subject_by_contact()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 10);
        var guestEmail = $"convidado{Guid.NewGuid():N}@x.com.br";
        var byEmail = await PlaceAsync(store.Shopper, product, "Convidado", "11911112222", guestEmail);
        var byPhone = await PlaceAsync(store.Shopper, product, "Convidado Tel", "11933334444", null);
        var other = await PlaceAsync(store.Shopper, product, "Outro", "11955556666", "outro@x.com.br");
        await RegisterEventAsync(store, "Convidado", "11911112222", guestEmail);

        using (var export = await (await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email = guestEmail.ToUpperInvariant(), phone = "11933334444" })).ReadJsonAsync())
        {
            export.Data().GetProperty("account").ValueKind.ShouldBe(JsonValueKind.Null);
            export.Data().GetProperty("orders").EnumerateArray().Select(x => x.GetProperty("id").GetString()).Order().ShouldBe(new[] { byEmail, byPhone }.Order());
            export.Data().GetProperty("eventRegistrations").GetArrayLength().ShouldBe(1);
        }

        (await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email = "nao-e-email" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var open = await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/erase", new { email = guestEmail });
        open.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        await SettleAsync(store, byEmail);
        var erased = await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/erase", new { email = guestEmail });
        erased.StatusCode.ShouldBe(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());
        using (var result = await erased.ReadJsonAsync())
        {
            result.Data().GetProperty("ordersAnonymized").GetInt32().ShouldBe(1);
            result.Data().GetProperty("registrationsDeleted").GetInt32().ShouldBe(1);
            result.Data().GetProperty("accountDeleted").GetBoolean().ShouldBeFalse();
        }

        using var untouched = await store.GetJsonAsync($"/api/v1/orders/{other}");
        untouched.Data().GetProperty("order").GetProperty("customerName").GetString().ShouldBe("Outro");
        using var pending = await store.GetJsonAsync($"/api/v1/orders/{byPhone}");
        pending.Data().GetProperty("order").GetProperty("customerName").GetString().ShouldBe("Convidado Tel");
    }

    [Fact]
    public async Task Another_store_never_sees_or_erases_the_subject_and_roles_are_enforced()
    {
        var storeA = await StoreKit.CreateAsync(factory);
        var storeB = await StoreKit.CreateAsync(factory);
        var product = await storeA.ProductAsync(stock: 10);
        var email = $"x{Guid.NewGuid():N}@titular.com.br";
        var order = await PlaceAsync(storeA.Shopper, product, "Titular A", "11911110000", email);
        await SettleAsync(storeA, order);

        using (var theirs = await (await storeB.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email })).ReadJsonAsync())
        {
            theirs.Data().GetProperty("orders").GetArrayLength().ShouldBe(0);
        }

        using (var erased = await (await storeB.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/erase", new { email })).ReadJsonAsync())
        {
            erased.Data().GetProperty("ordersAnonymized").GetInt32().ShouldBe(0);
        }

        using var intact = await storeA.GetJsonAsync($"/api/v1/orders/{order}");
        intact.Data().GetProperty("order").GetProperty("customerName").GetString().ShouldBe("Titular A");

        // Papéis: só o dono (master) atende titulares; só cliente logado usa me/*.
        var manager = await storeA.StaffAsync("gerente");
        (await manager.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await storeA.Shopper.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await storeA.Admin.GetAsync("/api/v1/privacy/me/export")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await storeA.Shopper.GetAsync("/api/v1/privacy/me/export")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await storeA.Admin.PostAsJsonAsync("/api/v1/privacy/me/erase", new { password = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Requests_are_throttled()
    {
        var store = await StoreKit.CreateAsync(factory);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++)
        {
            statuses.Add((await store.Admin.PostAsJsonAsync("/api/v1/privacy/subjects/export", new { email = "limite@x.com.br" })).StatusCode);
        }

        statuses.Count(s => s == HttpStatusCode.OK).ShouldBe(5);
        statuses.Count(s => s == HttpStatusCode.TooManyRequests).ShouldBe(2);
    }
}
