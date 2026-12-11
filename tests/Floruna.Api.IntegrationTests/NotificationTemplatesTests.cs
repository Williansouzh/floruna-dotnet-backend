using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Textos versionados das mensagens ao cliente: a v1 nasce padrão e cada publicação cria a versão seguinte.</summary>
[Collection(ApiCollection.Name)]
public sealed class NotificationTemplatesTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task List_returns_the_four_defaults_at_version_one_and_is_stable()
    {
        var store = await StoreKit.CreateAsync(factory);

        for (var i = 0; i < 2; i++)
        {
            using var list = await store.GetJsonAsync("/api/v1/notification-templates");
            var items = list.Data().GetProperty("notificationTemplates").EnumerateArray().ToList();
            items.Select(t => t.GetProperty("key").GetString()).ShouldBe(["orderConfirmation", "deliveryUpdate", "occasionReminder", "abandonedCart"]);
            items.ShouldAllBe(t => t.GetProperty("version").GetInt32() == 1 && t.GetProperty("active").GetBoolean() && t.GetProperty("source").GetString() == "default");
            items[0].TryGetProperty("tenantId", out _).ShouldBeFalse();
            items[0].GetProperty("publishedBy").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task Publish_creates_the_next_version_and_keeps_the_previous_readable()
    {
        var store = await StoreKit.CreateAsync(factory);

        var response = await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/orderConfirmation", new { subject = "Recebido! {{storeName}}", body = "Oi {{customerName}}, pedido {{orderId}} no valor {{total}}." });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using (var published = await response.ReadJsonAsync())
        {
            var template = published.Data().GetProperty("notificationTemplate");
            template.GetProperty("version").GetInt32().ShouldBe(2);
            template.GetProperty("source").GetString().ShouldBe("store");
            template.GetProperty("active").GetBoolean().ShouldBeTrue();
            template.GetProperty("publishedBy").GetString().ShouldNotBeNullOrEmpty();
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/orderConfirmation", new { subject = "Terceira", body = "Versão três." })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var versions = await store.GetJsonAsync("/api/v1/notification-templates/orderConfirmation/versions");
        var all = versions.Data().GetProperty("notificationTemplateVersions").EnumerateArray().ToList();
        all.Select(v => v.GetProperty("version").GetInt32()).ShouldBe([3, 2, 1]);
        all.Select(v => v.GetProperty("active").GetBoolean()).ShouldBe([true, false, false]);

        using var active = await store.GetJsonAsync("/api/v1/notification-templates");
        active.Data().GetProperty("notificationTemplates")[0].GetProperty("version").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task Publish_refuses_unknown_variables_unknown_keys_and_bad_lengths()
    {
        var store = await StoreKit.CreateAsync(factory);

        var unknownVar = await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/abandonedCart", new { subject = "Oi {{orderId}}", body = "texto" });
        unknownVar.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await unknownVar.Content.ReadAsStringAsync());

        (await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/nada", new { subject = "abc", body = "abc" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/abandonedCart", new { subject = "a", body = "abc" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/abandonedCart", new { subject = "abc", body = new string('x', 501) })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.GetAsync("/api/v1/notification-templates/nada/versions")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var versions = await store.GetJsonAsync("/api/v1/notification-templates/abandonedCart/versions");
        versions.Data().GetProperty("notificationTemplateVersions").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Stores_are_isolated_and_permissions_are_enforced()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        (await store.Admin.PutAsJsonAsync("/api/v1/notification-templates/deliveryUpdate", new { subject = "Só da loja A", body = "Texto da loja A" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var theirs = await other.GetJsonAsync("/api/v1/notification-templates");
        theirs.Data().GetProperty("notificationTemplates")[1].GetProperty("version").GetInt32().ShouldBe(1);

        // Anônimo e papel sem acesso administrativo são barrados; a gerência publica pelo padrão do papel.
        (await store.Shopper.GetAsync("/api/v1/notification-templates")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var cashier = await store.StaffAsync("caixa");
        (await cashier.GetAsync("/api/v1/notification-templates")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var manager = await store.StaffAsync("gerente");
        (await manager.PutAsJsonAsync("/api/v1/notification-templates/abandonedCart", new { subject = "Gerente", body = "Pode" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Negar communications.manage tira só a escrita; a leitura continua.
        using var staff = await store.GetJsonAsync("/api/v1/users");
        var managerId = staff.Data().GetProperty("users").EnumerateArray().First(u => u.GetProperty("role").GetString() == "gerente").GetProperty("id").GetString();
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "communications.manage", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PutAsJsonAsync("/api/v1/notification-templates/abandonedCart", new { subject = "Negado", body = "Negado" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync("/api/v1/notification-templates")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Concurrent_publishers_end_up_with_a_single_active_version()
    {
        var store = await StoreKit.CreateAsync(factory);
        var calls = Enumerable.Range(0, 4).Select(i => store.Admin.PutAsJsonAsync("/api/v1/notification-templates/occasionReminder", new { subject = $"Texto {i}", body = $"Corpo {i}" }));
        var responses = await Task.WhenAll(calls);
        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK);

        using var versions = await store.GetJsonAsync("/api/v1/notification-templates/occasionReminder/versions");
        var all = versions.Data().GetProperty("notificationTemplateVersions").EnumerateArray().ToList();
        all.Select(v => v.GetProperty("version").GetInt32()).ShouldBe([5, 4, 3, 2, 1]);
        all.Count(v => v.GetProperty("active").GetBoolean()).ShouldBe(1);
    }
}
