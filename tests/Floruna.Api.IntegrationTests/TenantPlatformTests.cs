using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Audit;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Rotas públicas da loja (current, public-stats, tls-allowed), PATCH /me e go-live.</summary>
[Collection(ApiCollection.Name)]
public sealed class TenantPlatformTests(FlorunaApiFactory factory)
{
    // ── GET /tenants/current ─────────────────────────────────────────────

    [Fact]
    public async Task Current_is_public_and_a_new_store_is_a_draft()
    {
        var (slug, _, _, _) = await factory.NewStoreAsync();

        var response = await factory.ForStore(slug).GetAsync("/api/v1/tenants/current");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("name").GetString().ShouldBe("Loja de Teste");
        data.GetProperty("slug").GetString().ShouldBe(slug);
        data.GetProperty("live").GetBoolean().ShouldBeFalse();
        data.GetProperty("verified").GetBoolean().ShouldBeFalse();
        data.GetProperty("locales").GetProperty("default").GetString().ShouldBe("pt-BR");
        data.GetProperty("locales").GetProperty("supported").EnumerateArray().Select(l => l.GetString()).ShouldBe(["pt-BR"]);
    }

    [Fact]
    public async Task Current_of_an_unknown_host_is_not_found()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("x-tenant-host", "loja-que-nao-existe.exemplo.test");

        (await client.GetAsync("/api/v1/tenants/current")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Current_turns_live_after_go_live_and_hides_the_draft_again_on_unpublish()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        await owner.PrepareForGoLiveAsync();
        var visitor = factory.ForStore(slug);

        (await owner.PostAsync("/api/v1/tenants/me/go-live", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var live = await (await visitor.GetAsync("/api/v1/tenants/current")).ReadJsonAsync())
        {
            live.Data().GetProperty("live").GetBoolean().ShouldBeTrue();
            live.Data().GetProperty("verified").GetBoolean().ShouldBeFalse(); // sem domínio próprio verificado
        }

        (await owner.DeleteAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var draft = await (await visitor.GetAsync("/api/v1/tenants/current")).ReadJsonAsync();
        draft.Data().GetProperty("live").GetBoolean().ShouldBeFalse();
    }

    // ── GET /tenants/public-stats ────────────────────────────────────────

    [Fact]
    public async Task Public_stats_counts_published_stores()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();
        await owner.PrepareForGoLiveAsync();
        using var before = await (await factory.CreateClient().GetAsync("/api/v1/tenants/public-stats")).ReadJsonAsync();
        var liveBefore = before.Data().GetProperty("liveStores").GetInt32();

        await owner.PostAsync("/api/v1/tenants/me/go-live", null);

        using var after = await (await factory.CreateClient().GetAsync("/api/v1/tenants/public-stats")).ReadJsonAsync();
        after.Data().GetProperty("liveStores").GetInt32().ShouldBe(liveBefore + 1);
    }

    // ── GET /tenants/tls-allowed ─────────────────────────────────────────

    [Fact]
    public async Task Tls_allowed_answers_200_for_served_hosts_and_404_for_the_rest()
    {
        var (slug, _, _, _) = await factory.NewStoreAsync();
        // Em Development o domínio da plataforma é "localhost" (que nunca recebe certificado): aqui vale o de produção.
        using var api = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(config =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Platform:Domain"] = "floruna.com.br" })));
        var client = api.CreateClient();

        using (var ok = await (await client.GetAsync($"/api/v1/tenants/tls-allowed?domain={slug}.floruna.com.br")).ReadJsonAsync())
        {
            ok.Data().GetProperty("allowed").GetBoolean().ShouldBeTrue();
        }

        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=floruna.com.br")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=loja-inexistente-xyz.floruna.com.br")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=a.b.floruna.com.br")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=outro-dominio.com")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=localhost")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/tenants/tls-allowed?domain=10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/tenants/tls-allowed")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ── PATCH /tenants/me ────────────────────────────────────────────────

    [Fact]
    public async Task Owner_updates_name_onboarding_profile_and_locales()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        var response = await owner.PatchAsJsonAsync("/api/v1/tenants/me", new
        {
            name = "Floricultura Nova",
            onboardingCompleted = true,
            profile = new { personality = "romantica", occasions = new[] { "casamentos", "presentes" }, goal = "venderEntregar", region = "Campinas" },
            supportedLocales = new[] { "en-US" },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("name").GetString().ShouldBe("Floricultura Nova");
        data.GetProperty("onboardingCompleted").GetBoolean().ShouldBeTrue();
        data.GetProperty("profile").GetProperty("personality").GetString().ShouldBe("romantica");
        data.GetProperty("profile").GetProperty("occasions").EnumerateArray().Select(o => o.GetString()).ShouldBe(["casamentos", "presentes"]);
        data.GetProperty("profile").GetProperty("region").GetString().ShouldBe("Campinas");
        // O idioma padrão entra na lista mesmo que o lojista o desmarque.
        data.GetProperty("locales").GetProperty("supported").EnumerateArray().Select(l => l.GetString()).ShouldBe(["pt-BR", "en-US"]);

        using var me = await (await owner.GetAsync("/api/v1/tenants/me")).ReadJsonAsync();
        me.Data().GetProperty("name").GetString().ShouldBe("Floricultura Nova");
        me.Data().GetProperty("profile").GetProperty("goal").GetString().ShouldBe("venderEntregar");
    }

    [Fact]
    public async Task Update_me_rejects_invalid_values_and_is_for_the_owner_only()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        (await owner.PatchAsJsonAsync("/api/v1/tenants/me", new { supportedLocales = new[] { "fr-FR" } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PatchAsJsonAsync("/api/v1/tenants/me", new { name = "x" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PatchAsJsonAsync("/api/v1/tenants/me", new { profile = new { personality = "inexistente" } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await owner.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email = $"caixa@{slug}.com.br", password = TestApi.StrongPassword, role = "caixa" });
        var cashier = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"caixa@{slug}.com.br"));
        (await cashier.PatchAsJsonAsync("/api/v1/tenants/me", new { name = "Invasão" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.ForStore(slug).PatchAsJsonAsync("/api/v1/tenants/me", new { name = "Invasão" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Tenant_me_reports_real_usage_and_ai_flag()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();
        await owner.CreateProductAsync("Um");
        await owner.CreateProductAsync("Dois");

        using var me = await (await owner.GetAsync("/api/v1/tenants/me")).ReadJsonAsync();

        me.Data().GetProperty("usage").GetProperty("products").GetInt32().ShouldBe(2);
        me.Data().GetProperty("usage").GetProperty("ordersThisMonth").GetInt32().ShouldBe(0);
        me.Data().GetProperty("aiCopyEnabled").GetBoolean().ShouldBeFalse();
        me.Data().GetProperty("referral").GetProperty("referrals").GetInt32().ShouldBe(0);
    }

    // ── POST /tenants/me/onboarding/copy ─────────────────────────────────

    [Fact]
    public async Task Onboarding_copy_is_unavailable_without_the_platform_ai_key()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        var response = await owner.PostAsJsonAsync("/api/v1/tenants/me/onboarding/copy", new { personality = "natural", occasions = new[] { "diaADia" }, region = "Recife" });

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await owner.PostAsJsonAsync("/api/v1/tenants/me/onboarding/copy", new { personality = "xx" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // ── POST /campaigns/copy ─────────────────────────────────────────────

    [Fact]
    public async Task Campaign_copy_is_unavailable_without_the_platform_ai_key_and_validates_the_name()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        (await owner.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Dia das Mães 2026" })).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await owner.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "x" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ── go-live ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Go_live_checklist_blocks_publishing_until_the_required_items_are_done()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        using (var status = await (await owner.GetAsync("/api/v1/tenants/me/go-live")).ReadJsonAsync())
        {
            status.Data().GetProperty("ready").GetBoolean().ShouldBeFalse();
            var items = status.Data().GetProperty("items").EnumerateArray().ToList();
            items.Select(i => i.GetProperty("key").GetString()).ShouldBe(["identity", "product", "payment", "contact"]);
            items.Count(i => i.GetProperty("done").GetBoolean()).ShouldBe(0);
            items.Single(i => i.GetProperty("key").GetString() == "contact").GetProperty("required").GetBoolean().ShouldBeFalse();
        }

        var blocked = await owner.PostAsync("/api/v1/tenants/me/go-live", null);
        blocked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var error = await blocked.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString().ShouldBe("A loja ainda não cumpriu os itens obrigatórios para publicar.");
        }

        await owner.PrepareForGoLiveAsync();
        using var published = await (await owner.PostAsync("/api/v1/tenants/me/go-live", null)).ReadJsonAsync();
        published.Data().GetProperty("live").GetBoolean().ShouldBeTrue();
        published.Data().GetProperty("ready").GetBoolean().ShouldBeTrue();
        var goLiveAt = published.Data().GetProperty("goLiveAt").GetString();
        goLiveAt.ShouldNotBeNull();

        // Publicar de novo é idempotente: mantém a data original e não duplica a auditoria.
        using var again = await (await owner.PostAsync("/api/v1/tenants/me/go-live", null)).ReadJsonAsync();
        again.Data().GetProperty("goLiveAt").GetString().ShouldBe(goLiveAt);
        (await AuditCountAsync(slug, TenantAuditActions.Published)).ShouldBe(1);

        (await owner.DeleteAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await owner.DeleteAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await AuditCountAsync(slug, TenantAuditActions.Unpublished)).ShouldBe(1);
    }

    [Fact]
    public async Task Go_live_depends_on_real_data_and_recomputes()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();
        await owner.PrepareForGoLiveAsync();
        await owner.PutAsJsonAsync("/api/v1/settings", new { whatsappNumber = "5511999999999" });

        using var ready = await (await owner.GetAsync("/api/v1/tenants/me/go-live")).ReadJsonAsync();
        ready.Data().GetProperty("items").EnumerateArray().All(i => i.GetProperty("done").GetBoolean()).ShouldBeTrue();

        // Tirar o chip de pagamento derruba o item (nunca fica guardado).
        await owner.PutAsJsonAsync("/api/v1/settings", new { pixKey = "" });
        using var after = await (await owner.GetAsync("/api/v1/tenants/me/go-live")).ReadJsonAsync();
        after.Data().GetProperty("ready").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Only_the_owner_publishes_but_managers_see_the_checklist()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        await owner.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email = $"ger@{slug}.com.br", password = TestApi.StrongPassword, role = "gerente" });
        var manager = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"ger@{slug}.com.br"));

        (await manager.GetAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PostAsync("/api/v1/tenants/me/go-live", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.DeleteAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.ForStore(slug).GetAsync("/api/v1/tenants/me/go-live")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<int> AuditCountAsync(string slug, string action)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Slug == TenantSlug.FromPersistence(slug));
        scope.ServiceProvider.GetRequiredService<Floruna.Application.Abstractions.TenantContext>()
            .Set(new Floruna.Application.Abstractions.ResolvedTenant(tenant.Id, slug, tenant.Status, TenantPlan.Free));
        return await db.AuditEntries.CountAsync(a => a.Action == action);
    }
}
