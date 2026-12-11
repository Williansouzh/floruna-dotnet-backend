using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Abstractions;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>QR code do app móvel (uso único, 2 min, preso à loja e à sessão) e idioma do painel (viaja no JWT).</summary>
[Collection(ApiCollection.Name)]
public sealed class AppPairingAndLocaleTests(FlorunaApiFactory factory)
{
    private const string ExpiredMessage = "QR code expirado ou já usado. Gere outro no painel.";

    [Fact]
    public async Task The_app_pairing_code_opens_the_same_session_once()
    {
        var store = await StoreKit.CreateAsync(factory);

        var created = await store.Admin.PostAsync("/api/v1/auth/admin/app-pairing", null);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var grant = await created.ReadJsonAsync();
        var code = grant.Data().GetProperty("code").GetString()!;
        code.Length.ShouldBe(64);
        var expiresAt = DateTimeOffset.Parse(grant.Data().GetProperty("expiresAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        (expiresAt - DateTimeOffset.UtcNow).ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(2));

        var exchange = await store.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code });
        exchange.StatusCode.ShouldBe(HttpStatusCode.OK, await exchange.Content.ReadAsStringAsync());
        using (var session = await exchange.ReadJsonAsync())
        {
            session.Data().GetProperty("user").GetProperty("email").GetString().ShouldBe(store.Email);
            var token = session.Data().GetProperty("accessToken").GetString()!;
            (await factory.ForStore(store.Slug, token).GetAsync("/api/v1/auth/me")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var reused = await store.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code });
        reused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var reusedBody = await reused.ReadJsonAsync();
        reusedBody.ErrorBody().GetProperty("message").GetString().ShouldBe(ExpiredMessage);
    }

    [Fact]
    public async Task A_code_from_one_store_does_not_open_another_and_unknown_codes_answer_the_same()
    {
        var storeA = await StoreKit.CreateAsync(factory);
        var storeB = await StoreKit.CreateAsync(factory);
        using var grant = await (await storeA.Admin.PostAsync("/api/v1/auth/admin/app-pairing", null)).ReadJsonAsync();
        var code = grant.Data().GetProperty("code").GetString()!;

        var elsewhere = await storeB.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code });
        elsewhere.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var unknown = await storeA.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code = new string('a', 64) });
        unknown.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var unknownBody = await unknown.ReadJsonAsync();
        unknownBody.ErrorBody().GetProperty("message").GetString().ShouldBe(ExpiredMessage);

        (await storeA.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code = "curto" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // A tentativa na loja errada não queimou o código na loja certa.
        (await storeA.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Signing_out_everywhere_invalidates_a_pending_code()
    {
        var store = await StoreKit.CreateAsync(factory);
        using var grant = await (await store.Admin.PostAsync("/api/v1/auth/admin/app-pairing", null)).ReadJsonAsync();
        var code = grant.Data().GetProperty("code").GetString()!;

        (await store.Admin.PostAsync("/api/v1/auth/admin/revoke-sessions", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await store.Shopper.PostAsJsonAsync("/api/v1/auth/admin/app-pairing/exchange", new { code }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Customers_and_support_sessions_cannot_create_a_code()
    {
        var store = await StoreKit.CreateAsync(factory);
        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente", email = $"c{Guid.NewGuid():N}@x.com.br", password = "senha1234" });
        using (var customer = await register.ReadJsonAsync())
        {
            var customerToken = customer.Data().GetProperty("accessToken").GetString()!;
            (await factory.ForStore(store.Slug, customerToken).PostAsync("/api/v1/auth/admin/app-pairing", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        var (platformSlug, superEmail) = await CreateSuperAdminAsync();
        var superToken = await factory.LoginStaffAsync(platformSlug, superEmail);
        using var impersonation = await (await factory.ForStore(platformSlug, superToken).PostAsync($"/api/v1/auth/admin/impersonate/{store.TenantId}", null)).ReadJsonAsync();
        var exchange = await store.Shopper.PostAsJsonAsync("/api/v1/auth/admin/impersonation/exchange", new { code = impersonation.Data().GetProperty("code").GetString() });
        using var support = await exchange.ReadJsonAsync();
        var supportToken = support.Data().GetProperty("accessToken").GetString()!;

        var denied = await factory.ForStore(store.Slug, supportToken).PostAsync("/api/v1/auth/admin/app-pairing", null);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var body = await denied.ReadJsonAsync();
        body.ErrorBody().GetProperty("message").GetString().ShouldBe("Sessões de suporte não podem conectar o app.");

        // O superadmin navegando pela loja também não gera: o QR é da própria loja.
        (await factory.ForStore(store.Slug, superToken).PostAsync("/api/v1/auth/admin/app-pairing", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Changing_the_locale_reissues_the_session_with_it_without_revoking_others()
    {
        var store = await StoreKit.CreateAsync(factory);

        var changed = await store.Admin.PatchAsJsonAsync("/api/v1/auth/admin/locale", new { locale = "en-US" });
        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());
        using (var body = await changed.ReadJsonAsync())
        {
            using var claims = TestApi.JwtPayload(body.Data().GetProperty("accessToken").GetString()!);
            claims.RootElement.GetProperty("locale").GetString().ShouldBe("en-US");
        }

        // Trocar de idioma não é evento de segurança: a sessão antiga continua valendo.
        (await store.Admin.GetAsync("/api/v1/auth/me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await store.Admin.PatchAsJsonAsync("/api/v1/auth/admin/locale", new { locale = "fr-FR" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var reset = await store.Admin.PatchAsJsonAsync("/api/v1/auth/admin/locale", new { locale = (string?)null });
        reset.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var resetBody = await reset.ReadJsonAsync();
        using var resetClaims = TestApi.JwtPayload(resetBody.Data().GetProperty("accessToken").GetString()!);
        resetClaims.RootElement.TryGetProperty("locale", out _).ShouldBeFalse();
    }

    private async Task<(string Slug, string Email)> CreateSuperAdminAsync()
    {
        var (slug, _) = await factory.SignupStoreAsync();
        var email = $"suporte@{slug}.com.br";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Slug == TenantSlug.FromPersistence(slug));
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(new ResolvedTenant(tenant.Id, slug, tenant.Status, TenantPlan.Free));
        var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(TestApi.StrongPassword);
        db.StaffUsers.Add(StaffUser.Create(tenant.Id, "Suporte", Email.Create(email).Value, hash, Roles.SuperAdmin, DateTimeOffset.UtcNow).Value);
        await db.SaveChangesAsync();
        return (slug, email);
    }
}
