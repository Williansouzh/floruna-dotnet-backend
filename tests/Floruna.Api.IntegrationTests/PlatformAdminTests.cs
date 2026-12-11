using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Operações de suporte da plataforma (superadmin): listar, ajustar, excluir lojas, equipe, domínios.</summary>
[Collection(ApiCollection.Name)]
public sealed class PlatformAdminTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task List_returns_paginated_stores_with_stats_and_summary()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (_, _, owner, id) = await factory.NewStoreAsync();
        await owner.CreateProductAsync("Um");
        await owner.CreateProductAsync("Dois");

        var response = await admin.GetAsync("/api/v1/tenants?page=1&limit=100");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("page").GetInt32().ShouldBe(1);
        data.GetProperty("limit").GetInt32().ShouldBe(100);
        data.GetProperty("total").GetInt32().ShouldBeGreaterThanOrEqualTo(2);
        data.GetProperty("pages").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        var summary = data.GetProperty("summary");
        summary.GetProperty("tenants").GetInt32().ShouldBeGreaterThanOrEqualTo(2);
        summary.GetProperty("trials").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        summary.GetProperty("newLast30d").GetInt32().ShouldBeGreaterThanOrEqualTo(2);
        summary.GetProperty("mrrCents").GetInt64().ShouldBeGreaterThanOrEqualTo(0);

        var mine = data.GetProperty("tenants").EnumerateArray().Single(t => t.GetProperty("id").GetString() == id.ToString());
        mine.GetProperty("stats").GetProperty("products").GetInt32().ShouldBe(2);
        mine.GetProperty("stats").GetProperty("admins").GetInt32().ShouldBe(1);
        mine.GetProperty("stats").GetProperty("orders").GetInt32().ShouldBe(0);
        mine.GetProperty("plan").GetString().ShouldBe("free");
        mine.GetProperty("status").GetString().ShouldBe("active");
        mine.TryGetProperty("subscriptionId", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task List_paginates_and_validates_the_query()
    {
        var admin = await factory.NewSuperAdminAsync();
        await factory.NewStoreAsync();
        await factory.NewStoreAsync();

        using var page = await (await admin.GetAsync("/api/v1/tenants?page=1&limit=1")).ReadJsonAsync();
        page.Data().GetProperty("tenants").GetArrayLength().ShouldBe(1);
        page.Data().GetProperty("pages").GetInt32().ShouldBeGreaterThanOrEqualTo(3);

        (await admin.GetAsync("/api/v1/tenants?limit=101")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.GetAsync("/api/v1/tenants?page=0")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Platform_routes_are_for_the_superadmin_only()
    {
        var (slug, _, owner, id) = await factory.NewStoreAsync();
        var anonymous = factory.ForStore(slug);

        foreach (var client in new[] { owner, anonymous })
        {
            var expected = ReferenceEquals(client, owner) ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized;
            (await client.GetAsync("/api/v1/tenants")).StatusCode.ShouldBe(expected);
            (await client.GetAsync("/api/v1/tenants/custom-domains")).StatusCode.ShouldBe(expected);
            (await client.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { plan = "pro" })).StatusCode.ShouldBe(expected);
            (await client.DeleteAsync($"/api/v1/tenants/{id}?confirm={slug}")).StatusCode.ShouldBe(expected);
            (await client.GetAsync($"/api/v1/tenants/{id}/users")).StatusCode.ShouldBe(expected);
            (await client.PatchAsJsonAsync($"/api/v1/tenants/{id}/users/{Guid.NewGuid()}/password", new { password = "uma-senha-bem-longa" })).StatusCode.ShouldBe(expected);
        }
    }

    [Fact]
    public async Task Patch_changes_name_status_and_plan_and_a_suspended_store_stops_serving()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (slug, _, _, id) = await factory.NewStoreAsync();

        using (var renamed = await (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { name = "Nome do Suporte", plan = "essential" })).ReadJsonAsync())
        {
            renamed.Data().GetProperty("name").GetString().ShouldBe("Nome do Suporte");
            renamed.Data().GetProperty("plan").GetString().ShouldBe("essential");
            renamed.Data().GetProperty("effectivePlan").GetString().ShouldBe("essential");
        }

        using (var suspended = await (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { status = "suspended" })).ReadJsonAsync())
        {
            suspended.Data().GetProperty("status").GetString().ShouldBe("suspended");
        }

        (await factory.ForStore(slug).GetAsync("/api/v1/products")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { status = "active" });
        (await factory.ForStore(slug).GetAsync("/api/v1/products")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Patch_validates_and_404s()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (_, _, _, id) = await factory.NewStoreAsync();

        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { plan = "diamante" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { status = "banida" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { name = "x" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { customDomain = "nao é domínio" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{Guid.NewGuid()}", new { plan = "pro" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Downgrade_by_support_reconciles_the_store_to_the_free_plan()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (slug, _, owner, id) = await factory.NewStoreAsync();
        for (var i = 0; i < 27; i++)
        {
            await owner.CreateProductAsync($"Produto {i}");
        }

        await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "mercadopago", mercadoPagoAccessToken = "APP_USR-x" });
        // Plano grátis SEM teste vigente: encerra o teste direto no banco (o suporte não mexe nisso).
        await EndTrialAsync(id);

        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { plan = "free" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var active = await (await owner.GetAsync("/api/v1/products?onlyActive=true&limit=100")).ReadJsonAsync();
        active.Data().GetProperty("products").GetArrayLength().ShouldBe(25);
        using var settings = await (await owner.GetAsync("/api/v1/settings/admin")).ReadJsonAsync();
        settings.Data().GetProperty("settings").GetProperty("paymentGateway").GetString().ShouldBe("none");

        // E agora o gateway é recusado no plano grátis.
        var denied = await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "mercadopago" });
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var body = await denied.ReadJsonAsync();
        body.ErrorBody().GetProperty("message").GetString().ShouldBe("Receber via gateway de pagamento é exclusivo do plano Profissional.");
        slug.ShouldNotBeNull();
    }

    [Fact]
    public async Task Support_grants_and_removes_a_custom_domain_and_the_tls_listing_shows_it()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (slug, _, _, id) = await factory.NewStoreAsync();
        var domain = $"www.{slug}.com.br";

        using (var granted = await (await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { customDomain = $"https://{domain}/" })).ReadJsonAsync())
        {
            granted.Data().GetProperty("customDomain").GetString().ShouldBe(domain);
            granted.Data().GetProperty("customDomainStatus").GetString().ShouldBe("verified");
        }

        using (var listing = await (await admin.GetAsync("/api/v1/tenants/custom-domains?limit=100")).ReadJsonAsync())
        {
            var mine = listing.Data().GetProperty("domains").EnumerateArray().Single(d => d.GetProperty("domain").GetString() == domain);
            mine.GetProperty("slug").GetString().ShouldBe(slug);
            mine.GetProperty("verifiedAt").GetString().ShouldNotBeNull();
            listing.Data().GetProperty("total").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        }

        (await factory.CreateClient().GetAsync($"/api/v1/tenants/tls-allowed?domain={domain}")).StatusCode.ShouldBe(HttpStatusCode.OK);

        await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { customDomain = string.Empty });
        using var after = await (await admin.GetAsync("/api/v1/tenants/custom-domains?limit=100")).ReadJsonAsync();
        after.Data().GetProperty("domains").EnumerateArray().Any(d => d.GetProperty("domain").GetString() == domain).ShouldBeFalse();
        (await factory.CreateClient().GetAsync($"/api/v1/tenants/tls-allowed?domain={domain}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Support_lists_the_team_and_resets_a_password_ending_the_sessions()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (slug, email, owner, id) = await factory.NewStoreAsync();
        using var me = await (await owner.GetAsync("/api/v1/auth/me")).ReadJsonAsync();
        var userId = me.Data().GetProperty("user").GetProperty("sub").GetString()!;

        using (var team = await (await admin.GetAsync($"/api/v1/tenants/{id}/users")).ReadJsonAsync())
        {
            var users = team.Data().GetProperty("users").EnumerateArray().ToList();
            users.Count.ShouldBe(1);
            users[0].GetProperty("email").GetString().ShouldBe(email);
            users[0].TryGetProperty("passwordHash", out _).ShouldBeFalse();
        }

        var reset = await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}/users/{userId}/password", new { password = "nova-senha-bem-longa-9" });
        reset.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var ok = await reset.ReadJsonAsync())
        {
            ok.Data().GetProperty("ok").GetBoolean().ShouldBeTrue();
        }

        (await owner.GetAsync("/api/v1/auth/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // sessões antigas caíram
        (await factory.ForStore(slug).PostAsJsonAsync("/api/v1/auth/admin/login", new { email, password = TestApi.StrongPassword })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await factory.ForStore(slug).PostAsJsonAsync("/api/v1/auth/admin/login", new { email, password = "nova-senha-bem-longa-9" })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Password_reset_validates_and_refuses_users_of_other_stores()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (_, _, ownerA, idA) = await factory.NewStoreAsync();
        var (_, _, _, idB) = await factory.NewStoreAsync();
        using var me = await (await ownerA.GetAsync("/api/v1/auth/me")).ReadJsonAsync();
        var userOfA = me.Data().GetProperty("user").GetProperty("sub").GetString()!;

        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{idA}/users/{userOfA}/password", new { password = "curta" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        // O usuário da loja A não existe "dentro" da loja B.
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{idB}/users/{userOfA}/password", new { password = "nova-senha-bem-longa-9" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PatchAsJsonAsync($"/api/v1/tenants/{Guid.NewGuid()}/users/{userOfA}/password", new { password = "nova-senha-bem-longa-9" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.GetAsync($"/api/v1/tenants/{Guid.NewGuid()}/users")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Purge_requires_a_suspended_store_and_the_exact_slug_then_removes_everything()
    {
        var admin = await factory.NewSuperAdminAsync();
        var (slug, _, owner, id) = await factory.NewStoreAsync();
        await owner.CreateProductAsync("Vai embora");
        await owner.PutAsJsonAsync("/api/v1/settings", new { whatsappNumber = "5511999999999" });

        (await admin.DeleteAsync($"/api/v1/tenants/{id}?confirm={slug}")).StatusCode.ShouldBe(HttpStatusCode.Conflict); // ativa
        await admin.PatchAsJsonAsync($"/api/v1/tenants/{id}", new { status = "suspended" });
        (await admin.DeleteAsync($"/api/v1/tenants/{id}")).StatusCode.ShouldBe(HttpStatusCode.Conflict); // sem confirmação
        (await admin.DeleteAsync($"/api/v1/tenants/{id}?confirm=outra-loja")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await admin.DeleteAsync($"/api/v1/tenants/{Guid.NewGuid()}?confirm=x")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var purged = await admin.DeleteAsync($"/api/v1/tenants/{id}?confirm={slug}");

        purged.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await purged.ReadJsonAsync();
        body.Data().GetProperty("slug").GetString().ShouldBe(slug);
        body.Data().GetProperty("tenantId").GetString().ShouldBe(id.ToString());
        var deleted = body.Data().GetProperty("deleted");
        deleted.GetProperty("products").GetInt32().ShouldBe(1);
        deleted.GetProperty("staff_users").GetInt32().ShouldBe(1);
        deleted.GetProperty("store_settings").GetInt32().ShouldBe(1);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        (await db.Tenants.AnyAsync(t => t.Id == new Floruna.SharedKernel.TenantId(id))).ShouldBeFalse();
        (await factory.ForStore(slug).GetAsync("/api/v1/tenants/current")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private async Task EndTrialAsync(Guid tenantId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        await db.Database.ExecuteSqlAsync($"UPDATE tenants SET trial_ends_at = now() - interval '1 day' WHERE id = {tenantId}");
        scope.ServiceProvider.GetRequiredService<Floruna.Application.Abstractions.ITenantResolver>().Invalidate();
    }
}
