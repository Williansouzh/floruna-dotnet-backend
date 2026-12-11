using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Payments;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Configuração de webhooks: segredo cifrado e mostrado uma vez, espelho como assinatura, tudo por loja.</summary>
[Collection(ApiCollection.Name)]
public sealed class IntegrationsTests(FlorunaApiFactory factory)
{
    private const string Url = "https://hooks.parceiro.com.br/floruna";

    [Fact]
    public async Task A_store_that_never_configured_sees_the_defaults()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        using var body = await store.GetJsonAsync("/api/v1/integrations");
        var data = body.Data();
        data.GetProperty("webhookUrl").GetString().ShouldBe(string.Empty);
        data.GetProperty("webhookActive").GetBoolean().ShouldBeFalse();
        data.GetProperty("webhookEvents").EnumerateArray().Select(e => e.GetString()).ShouldBe(["order.created", "order.placed", "order.status_changed"]);
        data.GetProperty("hasSecret").GetBoolean().ShouldBeFalse();
        data.GetProperty("lastDeliveryAt").ValueKind.ShouldBe(JsonValueKind.Null);
        data.GetProperty("endpointState").GetString().ShouldBe("healthy");
        data.TryGetProperty("secret", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task The_secret_is_created_once_stored_encrypted_and_only_rotates_on_request()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);

        var first = await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookUrl = Url, webhookActive = true, webhookEvents = new[] { "order.placed", "payment.paid", "order.placed" } });
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        string secret;
        using (var body = await first.ReadJsonAsync())
        {
            var data = body.Data();
            secret = data.GetProperty("secret").GetString()!;
            secret.ShouldStartWith("whsec_");
            data.GetProperty("hasSecret").GetBoolean().ShouldBeTrue();
            data.GetProperty("webhookActive").GetBoolean().ShouldBeTrue();
            data.GetProperty("webhookEvents").EnumerateArray().Select(e => e.GetString()).ShouldBe(["order.placed", "payment.paid"]);
        }

        // Lido de novo, o segredo não volta; no banco está cifrado e amarrado à loja.
        using (var again = await store.GetJsonAsync("/api/v1/integrations"))
        {
            again.Data().TryGetProperty("secret", out _).ShouldBeFalse();
            again.Data().GetProperty("hasSecret").GetBoolean().ShouldBeTrue();
        }

        await store.SeedAsync(async (db, tenant) =>
        {
            var stored = (await db.IntegrationConfigs.AsNoTracking().SingleAsync()).WebhookSecretEncrypted;
            stored.ShouldNotContain(secret);
            var protector = factory.Services.GetRequiredService<ISecretProtector>();
            protector.Unprotect(stored, Floruna.Application.Integrations.IntegrationSecretContexts.Webhook(tenant)).ShouldBe(secret);
            // A assinatura espelha a configuração, com o mesmo segredo.
            var subscription = await db.WebhookSubscriptions.AsNoTracking().SingleAsync();
            subscription.Url.ShouldBe(Url);
            subscription.Active.ShouldBeTrue();
            subscription.Events.ShouldBe(["order.placed", "payment.paid"]);
            subscription.SecretEncrypted.ShouldBe(stored);
        });

        // Atualizar sem pedir rotação mantém o segredo; pedir gira.
        using (var keep = await (await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookActive = false })).ReadJsonAsync())
        {
            keep.Data().TryGetProperty("secret", out _).ShouldBeFalse();
            keep.Data().GetProperty("webhookActive").GetBoolean().ShouldBeFalse();
            keep.Data().GetProperty("endpointState").GetString().ShouldBe("disabled");
        }

        using (var rotated = await (await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { rotateSecret = true, webhookActive = true })).ReadJsonAsync())
        {
            rotated.Data().GetProperty("secret").GetString().ShouldNotBe(secret);
            rotated.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
        }
    }

    [Fact]
    public async Task Bad_urls_events_and_activation_without_url_are_refused()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        async Task<HttpStatusCode> Put(object body) => (await store.Admin.PutAsJsonAsync("/api/v1/integrations", body)).StatusCode;

        (await Put(new { webhookUrl = "http://inseguro.com/x" })).ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { webhookUrl = "https://localhost/x" })).ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { webhookUrl = "https://169.254.169.254/latest" })).ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { webhookUrl = "https://user:pw@parceiro.com.br/x" })).ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { webhookUrl = "nao-e-url" })).ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { webhookEvents = new[] { "evento.inventado" } })).ShouldBe(HttpStatusCode.BadRequest);

        var noUrl = await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookActive = true });
        noUrl.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var error = await noUrl.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString().ShouldBe("Informe a URL antes de ativar o webhook.");
        }

        // Nenhuma tentativa gravou nada.
        using var after = await store.GetJsonAsync("/api/v1/integrations");
        after.Data().GetProperty("hasSecret").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Stores_are_isolated_even_with_the_same_endpoint()
    {
        var a = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var b = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        (await a.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookUrl = Url, webhookActive = true })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await b.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookUrl = Url })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var theirs = await b.GetJsonAsync("/api/v1/integrations");
        theirs.Data().GetProperty("webhookActive").GetBoolean().ShouldBeFalse();
        using var mine = await a.GetJsonAsync("/api/v1/integrations");
        mine.Data().GetProperty("webhookActive").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Plan_role_and_capability_are_enforced()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        (await store.Shopper.GetAsync("/api/v1/integrations")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await (await store.StaffAsync("caixa")).GetAsync("/api/v1/integrations")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Plano Profissional (e o teste do cadastro) não inclui integrações.
        var pro = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var denied = await pro.Admin.GetAsync("/api/v1/integrations");
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var error = await denied.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("PLAN_UPGRADE_REQUIRED");
        }

        var manager = await store.StaffAsync("gerente");
        (await manager.GetAsync("/api/v1/integrations")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var staff = await store.GetJsonAsync("/api/v1/users");
        var managerId = staff.Data().GetProperty("users").EnumerateArray().First(u => u.GetProperty("role").GetString() == "gerente").GetProperty("id").GetString();
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "integrations.manage", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync("/api/v1/integrations")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PutAsJsonAsync("/api/v1/integrations", new { webhookActive = false })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
