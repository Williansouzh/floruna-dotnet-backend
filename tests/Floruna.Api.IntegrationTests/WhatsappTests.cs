using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Payments;
using Floruna.Application.Whatsapp;
using Floruna.Domain.Whatsapp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Canal WhatsApp: configuração (token cifrado, nunca devolvido) e lista de conversas, sempre por loja. Sem chamada à Meta.</summary>
[Collection(ApiCollection.Name)]
public sealed class WhatsappTests(FlorunaApiFactory factory)
{
    private static string NewPhoneId() => $"phone-{Guid.NewGuid():N}"[..30];

    [Fact]
    public async Task A_store_that_never_configured_sees_an_empty_inactive_config()
    {
        var store = await StoreKit.CreateAsync(factory);
        using var body = await store.GetJsonAsync("/api/v1/whatsapp/config");
        var config = body.Data().GetProperty("whatsappConfig");
        config.GetProperty("wabaId").GetString().ShouldBe(string.Empty);
        config.GetProperty("phoneNumberId").GetString().ShouldBe(string.Empty);
        config.GetProperty("active").GetBoolean().ShouldBeFalse();
        config.GetProperty("hasAccessToken").GetBoolean().ShouldBeFalse();
        config.GetProperty("templates").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Update_stores_the_token_encrypted_and_never_returns_it()
    {
        var store = await StoreKit.CreateAsync(factory);
        var phone = NewPhoneId();
        var response = await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new
        {
            wabaId = "waba-123",
            phoneNumberId = phone,
            displayNumber = "(11) 99999-0000",
            accessToken = "EAAG-segredo-da-meta",
            templates = new[] { new { key = "orderConfirmed", name = "pedido_confirmado" } },
            active = true,
        });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        text.ShouldNotContain("EAAG-segredo-da-meta");
        using var body = JsonDocument.Parse(text);
        var config = body.RootElement.GetProperty("data").GetProperty("whatsappConfig");
        config.GetProperty("hasAccessToken").GetBoolean().ShouldBeTrue();
        config.GetProperty("active").GetBoolean().ShouldBeTrue();
        config.GetProperty("templates")[0].GetProperty("name").GetString().ShouldBe("pedido_confirmado");
        config.TryGetProperty("accessToken", out _).ShouldBeFalse();

        // No banco o token está cifrado e amarrado à loja.
        var stored = string.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            stored = (await db.WhatsappConfigs.AsNoTracking().SingleAsync()).AccessTokenEncrypted;
            var protector = factory.Services.GetRequiredService<ISecretProtector>();
            protector.Unprotect(stored, WhatsappSecretContexts.CloudApiToken(tenant)).ShouldBe("EAAG-segredo-da-meta");
            protector.Unprotect(stored, WhatsappSecretContexts.CloudApiToken(Floruna.SharedKernel.TenantId.New())).ShouldBeNull();
        });

        stored.ShouldNotContain("EAAG");

        // PUT parcial mantém o resto; token vazio limpa (e com o canal ativo é recusado).
        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { displayNumber = "(11) 98888-0000" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var after = await store.GetJsonAsync("/api/v1/whatsapp/config"))
        {
            var c = after.Data().GetProperty("whatsappConfig");
            c.GetProperty("displayNumber").GetString().ShouldBe("(11) 98888-0000");
            c.GetProperty("phoneNumberId").GetString().ShouldBe(phone);
            c.GetProperty("hasAccessToken").GetBoolean().ShouldBeTrue();
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { accessToken = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { accessToken = "", active = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var cleared = await store.GetJsonAsync("/api/v1/whatsapp/config");
        cleared.Data().GetProperty("whatsappConfig").GetProperty("hasAccessToken").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Activating_needs_credentials_and_bad_input_is_refused()
    {
        var store = await StoreKit.CreateAsync(factory);
        var blocked = await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { active = true });
        blocked.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var error = await blocked.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString().ShouldBe("Informe WABA, número e token antes de ativar o canal.");
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { templates = new[] { new { key = "inventado", name = "x" } } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { templates = new[] { new { key = "delivered", name = "" } } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { wabaId = new string('x', 61) })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Nada disso gravou.
        using var body = await store.GetJsonAsync("/api/v1/whatsapp/config");
        body.Data().GetProperty("whatsappConfig").GetProperty("active").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task A_number_serves_one_store_only()
    {
        var a = await StoreKit.CreateAsync(factory);
        var b = await StoreKit.CreateAsync(factory);
        var phone = NewPhoneId();
        (await a.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { phoneNumberId = phone })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var taken = await b.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { phoneNumberId = phone });
        taken.StatusCode.ShouldBe(HttpStatusCode.Conflict, await taken.Content.ReadAsStringAsync());
        using (var error = await taken.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString().ShouldBe("Este número já está vinculado a outra loja.");
        }

        // A loja B continua sem configuração; a A mantém o número.
        using var theirs = await b.GetJsonAsync("/api/v1/whatsapp/config");
        theirs.Data().GetProperty("whatsappConfig").GetProperty("phoneNumberId").GetString().ShouldBe(string.Empty);
        (await a.Admin.PutAsJsonAsync("/api/v1/whatsapp/config", new { phoneNumberId = phone })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Conversations_are_listed_newest_first_with_state_filter_limit_and_store_isolation()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        Guid older = Guid.Empty, newer = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            var now = DateTimeOffset.UtcNow;
            var first = ConversationRef.Open(tenant, "5511900000001", "555", "ext-1", now.AddMinutes(-10));
            var second = ConversationRef.Open(tenant, "5511900000002", "555", null, now.AddMinutes(-5));
            second.HandOffToHuman("cliente pediu atendente", now.AddMinutes(-1));
            db.ConversationRefs.AddRange(first, second);
            await db.SaveChangesAsync();
            older = first.Id;
            newer = second.Id;
        });
        await other.SeedAsync(async (db, tenant) =>
        {
            db.ConversationRefs.Add(ConversationRef.Open(tenant, "5511900000009", "777", null, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        });

        using (var all = await store.GetJsonAsync("/api/v1/whatsapp/conversations"))
        {
            var items = all.Data().GetProperty("conversations").EnumerateArray().ToList();
            items.Select(i => i.GetProperty("id").GetString()).ShouldBe([newer.ToString(), older.ToString()]);
            items[0].GetProperty("state").GetString().ShouldBe("handed_off");
            items[0].GetProperty("handoffReason").GetString().ShouldBe("cliente pediu atendente");
            items[0].GetProperty("consent").GetString().ShouldBe("unknown");
            items[1].GetProperty("externalConversationId").GetString().ShouldBe("ext-1");
            items[1].GetProperty("handedOffAt").ValueKind.ShouldBe(JsonValueKind.Null);
            items[0].TryGetProperty("tenantId", out _).ShouldBeFalse();
        }

        using (var open = await store.GetJsonAsync("/api/v1/whatsapp/conversations?state=open"))
        {
            open.Data().GetProperty("conversations").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldBe([older.ToString()]);
        }

        using (var one = await store.GetJsonAsync("/api/v1/whatsapp/conversations?limit=1"))
        {
            one.Data().GetProperty("conversations").GetArrayLength().ShouldBe(1);
        }

        foreach (var bad in new[] { "state=lost", "limit=0", "limit=201" })
        {
            (await store.Admin.GetAsync($"/api/v1/whatsapp/conversations?{bad}")).StatusCode.ShouldBe(HttpStatusCode.BadRequest, bad);
        }
    }

    [Fact]
    public async Task Plan_role_and_capability_are_enforced()
    {
        var store = await StoreKit.CreateAsync(factory);
        (await store.Shopper.GetAsync("/api/v1/whatsapp/config")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var cashier = await store.StaffAsync("caixa");
        (await cashier.GetAsync("/api/v1/whatsapp/config")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Plano grátis não tem o recurso.
        var free = await factory.CreateFreeStoreOwnerAsync();
        var denied = await free.GetAsync("/api/v1/whatsapp/config");
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var error = await denied.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("PLAN_UPGRADE_REQUIRED");
        }

        // A gerência tem channel.manage pelo papel; negar tira.
        var manager = await store.StaffAsync("gerente");
        (await manager.GetAsync("/api/v1/whatsapp/config")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var staff = await store.GetJsonAsync("/api/v1/users");
        var managerId = staff.Data().GetProperty("users").EnumerateArray().First(u => u.GetProperty("role").GetString() == "gerente").GetProperty("id").GetString();
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "channel.manage", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync("/api/v1/whatsapp/config")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PutAsJsonAsync("/api/v1/whatsapp/config", new { displayNumber = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
