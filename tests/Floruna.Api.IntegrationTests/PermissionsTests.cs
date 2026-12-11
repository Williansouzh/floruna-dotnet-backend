using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class PermissionsTests(FlorunaApiFactory factory)
{
    private static async Task<string> AddManagerAsync(StoreKit store)
    {
        var email = $"gerente{Guid.NewGuid():N}@loja.com.br";
        var created = await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email, password = TestApi.StrongPassword, role = "gerente" });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var body = await created.ReadJsonAsync();
        return body.Data().GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Catalog_lists_the_capabilities_and_mine_shows_the_role_default()
    {
        var store = await StoreKit.CreateAsync(factory);

        using var catalog = await store.GetJsonAsync("/api/v1/permissions/catalog");
        catalog.Data().GetProperty("capabilities").GetArrayLength().ShouldBe(14);

        using var mine = await store.GetJsonAsync("/api/v1/users/me/permissions");
        mine.Data().GetProperty("role").GetString().ShouldBe("master");
        mine.Data().GetProperty("capabilities").GetArrayLength().ShouldBe(14);
    }

    [Fact]
    public async Task Owner_can_grant_and_deny_then_reset_and_the_effective_set_follows()
    {
        var store = await StoreKit.CreateAsync(factory);
        var managerId = await AddManagerAsync(store);

        using (var before = await store.GetJsonAsync($"/api/v1/users/{managerId}/permissions"))
        {
            before.Data().GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ShouldNotContain("team.manage");
        }

        var granted = await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "team.manage", effect = "allow", reason = "braço direito" });
        granted.StatusCode.ShouldBe(HttpStatusCode.OK, await granted.Content.ReadAsStringAsync());
        using (var body = await granted.ReadJsonAsync())
        {
            body.Data().GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ShouldContain("team.manage");
            body.Data().GetProperty("grants")[0].GetProperty("reason").GetString().ShouldBe("braço direito");
        }

        // Negar o que o papel dá: decidir de novo sobrescreve (uma linha só).
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "orders.refund", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var after = await store.GetJsonAsync($"/api/v1/users/{managerId}/permissions"))
        {
            after.Data().GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ShouldNotContain("orders.refund");
            after.Data().GetProperty("grants").GetArrayLength().ShouldBe(2);
        }

        var reset = await store.Admin.DeleteAsync($"/api/v1/users/{managerId}/permissions/orders.refund");
        reset.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var final = await reset.ReadJsonAsync();
        final.Data().GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ShouldContain("orders.refund");
        final.Data().GetProperty("grants").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task A_granted_manager_can_manage_permissions_and_a_plain_manager_cannot()
    {
        var store = await StoreKit.CreateAsync(factory);
        var email = $"g{Guid.NewGuid():N}@loja.com.br";
        var created = await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email, password = TestApi.StrongPassword, role = "gerente" });
        using var createdBody = await created.ReadJsonAsync();
        var managerId = createdBody.Data().GetProperty("id").GetString()!;
        var manager = factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, email));

        (await manager.GetAsync($"/api/v1/users/{managerId}/permissions")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "team.manage", effect = "allow" });

        (await manager.GetAsync($"/api/v1/users/{managerId}/permissions")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var mine = await manager.GetAsync("/api/v1/users/me/permissions").ContinueWith(t => t.Result.ReadJsonAsync()).Unwrap();
        mine.Data().GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ShouldContain("team.manage");
    }

    [Fact]
    public async Task Lockout_guards_and_validation()
    {
        var store = await StoreKit.CreateAsync(factory);
        using var me = await store.GetJsonAsync("/api/v1/users");
        var ownerId = me.Data().GetProperty("users")[0].GetProperty("id").GetString()!;
        var managerId = await AddManagerAsync(store);

        // Ninguém decide sobre a própria permissão.
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{ownerId}/permissions", new { capability = "pos.operate", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await store.Admin.DeleteAsync($"/api/v1/users/{ownerId}/permissions/pos.operate")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "nao.existe", effect = "allow" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "pos.operate", effect = "talvez" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.GetAsync($"/api/v1/users/{Guid.NewGuid()}/permissions")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Shopper.GetAsync("/api/v1/users/me/permissions")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Removing_a_member_drops_the_grants()
    {
        var store = await StoreKit.CreateAsync(factory);
        var managerId = await AddManagerAsync(store);
        await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "finance.read", effect = "deny" });

        (await store.Admin.DeleteAsync($"/api/v1/users/{managerId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await store.Admin.GetAsync($"/api/v1/users/{managerId}/permissions")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
