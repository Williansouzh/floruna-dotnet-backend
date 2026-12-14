using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Assinatura do SaaS (planos, status, upgrade, cancelamento, webhook, histórico) e contador de storage.</summary>
[Collection(ApiCollection.Name)]
public sealed class BillingAndStorageTests(FlorunaApiFactory factory)
{
    // ── GET /billing/plans ───────────────────────────────────────────────

    [Fact]
    public async Task Plans_are_public_with_prices_limits_and_labels()
    {
        using var body = await (await factory.CreateClient().GetAsync("/api/v1/billing/plans")).ReadJsonAsync();
        var data = body.Data();

        data.GetProperty("proPlanPrice").GetInt64().ShouldBe(14_900);
        data.GetProperty("prices").GetProperty("free").GetInt64().ShouldBe(0);
        data.GetProperty("prices").GetProperty("essential").GetInt64().ShouldBe(7_900);
        data.GetProperty("prices").GetProperty("complete").GetInt64().ShouldBe(24_900);
        data.GetProperty("labels").GetProperty("pro").GetString().ShouldBe("Profissional");
        data.GetProperty("plans").GetProperty("free").GetProperty("maxProducts").GetInt32().ShouldBe(25);
        data.GetProperty("plans").GetProperty("complete").GetProperty("allowFiscal").GetBoolean().ShouldBeTrue();
        // Frete nacional (Melhor Envio): só do Profissional em diante — o painel decide a tela por este limite.
        data.GetProperty("plans").GetProperty("free").GetProperty("allowShipping").GetBoolean().ShouldBeFalse();
        data.GetProperty("plans").GetProperty("essential").GetProperty("allowShipping").GetBoolean().ShouldBeFalse();
        data.GetProperty("plans").GetProperty("pro").GetProperty("allowShipping").GetBoolean().ShouldBeTrue();
        data.GetProperty("plans").GetProperty("complete").GetProperty("allowShipping").GetBoolean().ShouldBeTrue();
        data.GetProperty("plans").GetProperty("pro").GetProperty("maxStorageBytes").GetInt64().ShouldBe(5L * 1024 * 1024 * 1024);
    }

    // ── GET /billing/status ──────────────────────────────────────────────

    [Fact]
    public async Task Status_of_a_new_store_is_the_free_trial_of_pro()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        using var body = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync();
        var data = body.Data();

        data.GetProperty("plan").GetString().ShouldBe("free");
        data.GetProperty("effectivePlan").GetString().ShouldBe("pro");
        data.GetProperty("planLabel").GetString().ShouldBe("Profissional");
        data.GetProperty("inTrial").GetBoolean().ShouldBeTrue();
        data.GetProperty("trialDaysLeft").GetInt32().ShouldBeInRange(13, 14);
        data.GetProperty("hasActiveSubscription").GetBoolean().ShouldBeFalse();
        data.GetProperty("billingEnabled").GetBoolean().ShouldBeFalse(); // sem token da plataforma neste ambiente de teste
        data.GetProperty("pastDueSince").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        data.GetProperty("graceDaysLeft").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        data.GetProperty("limits").GetProperty("maxUsers").GetInt32().ShouldBe(5);
    }

    [Fact]
    public async Task Courtesy_trial_of_another_plan_is_what_status_and_tenant_me_report()
    {
        var (_, _, owner, id) = await factory.NewStoreAsync();
        using (var scope = factory.Services.CreateScope())
        {
            // Cortesia da plataforma (ex.: Completo para cliente parceira): o teste grátis vale como esse plano.
            await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database
                .ExecuteSqlAsync($"UPDATE tenants SET trial_plan = 'Complete' WHERE id = {id}");
            scope.ServiceProvider.GetRequiredService<Floruna.Application.Abstractions.ITenantResolver>().Invalidate();
        }

        using var status = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync();
        status.Data().GetProperty("plan").GetString().ShouldBe("free");
        status.Data().GetProperty("effectivePlan").GetString().ShouldBe("complete");
        status.Data().GetProperty("planLabel").GetString().ShouldBe("Completo");
        status.Data().GetProperty("limits").GetProperty("maxUsers").GetInt32().ShouldBe(15);
        using var me = await (await owner.GetAsync("/api/v1/tenants/me")).ReadJsonAsync();
        me.Data().GetProperty("effectivePlan").GetString().ShouldBe("complete");
    }

    [Fact]
    public async Task Billing_status_and_history_are_for_the_panel_only()
    {
        var (slug, _, _, _) = await factory.NewStoreAsync();

        (await factory.ForStore(slug).GetAsync("/api/v1/billing/status")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await factory.ForStore(slug).GetAsync("/api/v1/billing/history")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ── POST /billing/upgrade ────────────────────────────────────────────

    [Fact]
    public async Task Upgrade_is_unavailable_when_the_platform_has_no_gateway_credential()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        var response = await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "pro" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var body = await response.ReadJsonAsync();
        body.ErrorBody().GetProperty("message").GetString().ShouldBe("Assinaturas indisponíveis no momento — contate o suporte da plataforma.");
    }

    [Fact]
    public async Task Upgrade_validates_the_plan_and_the_role()
    {
        var gateway = new FakePlatformSubscriptionGateway();
        using var api = factory.WithBilling(gateway);
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = api.ForStore(slug, await factory.LoginStaffAsync(slug, email));

        (await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "free" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "ouro" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await owner.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email = $"g@{slug}.com.br", password = TestApi.StrongPassword, role = "gerente" });
        var manager = api.ForStore(slug, await factory.LoginStaffAsync(slug, $"g@{slug}.com.br"));
        (await manager.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "pro" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync("/api/v1/billing/status")).StatusCode.ShouldBe(HttpStatusCode.OK);
        gateway.Created.ShouldBe(0);
    }

    [Fact]
    public async Task Full_subscription_lifecycle_activate_change_cancel()
    {
        var gateway = new FakePlatformSubscriptionGateway();
        using var api = factory.WithBilling(gateway);
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = api.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        var anonymous = api.CreateClient();

        // 1. Upgrade: devolve o checkout; o plano só muda quando o gateway AUTORIZA.
        var upgrade = await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "essential" });
        upgrade.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var checkout = await upgrade.ReadJsonAsync();
        checkout.Data().GetProperty("checkoutUrl").GetString()!.ShouldStartWith("https://mp.test/checkout/");
        var subscriptionId = gateway.Subscriptions.Keys.Single();
        gateway.Subscriptions[subscriptionId].AmountCents.ShouldBe(7_900);
        gateway.LastToken.ShouldBe("platform-token-de-teste");

        using (var pending = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            pending.Data().GetProperty("plan").GetString().ShouldBe("free");
            pending.Data().GetProperty("billingEnabled").GetBoolean().ShouldBeTrue();
            pending.Data().GetProperty("hasActiveSubscription").GetBoolean().ShouldBeTrue();
        }

        // 2. Webhook de aviso ANTES de autorizar não muda nada; o conteúdo do corpo não é confiável.
        (await Webhook(anonymous, subscriptionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var stillFree = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            stillFree.Data().GetProperty("plan").GetString().ShouldBe("free");
        }

        // 3. Gateway autoriza: o webhook consulta o estado real e ativa o plano pendente.
        gateway.SetStatus(subscriptionId, "authorized");
        (await Webhook(anonymous, subscriptionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var active = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            active.Data().GetProperty("plan").GetString().ShouldBe("essential");
            active.Data().GetProperty("effectivePlan").GetString().ShouldBe("essential");
            active.Data().GetProperty("planLabel").GetString().ShouldBe("Essencial");
            active.Data().GetProperty("inTrial").GetBoolean().ShouldBeFalse();
            active.Data().GetProperty("planActivatedAt").GetString().ShouldNotBeNull();
        }

        // 4. Mesmo plano: recusado. Outro plano: ALTERA a assinatura existente (nada de duas cobranças).
        (await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "essential" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var changed = await (await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "complete" })).ReadJsonAsync())
        {
            changed.Data().GetProperty("changed").GetBoolean().ShouldBeTrue();
        }

        gateway.Created.ShouldBe(1);
        gateway.Subscriptions[subscriptionId].AmountCents.ShouldBe(24_900);

        // 5. Cancela: volta ao grátis na hora (e fora do teste, que já foi consumido pelo pago).
        using (var cancelled = await (await owner.PostAsync("/api/v1/billing/cancel", null)).ReadJsonAsync())
        {
            cancelled.Data().GetProperty("ok").GetBoolean().ShouldBeTrue();
        }

        gateway.Subscriptions[subscriptionId].Status.ShouldBe("cancelled");
        using (var free = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            free.Data().GetProperty("plan").GetString().ShouldBe("free");
            free.Data().GetProperty("hasActiveSubscription").GetBoolean().ShouldBeFalse();
        }

        (await owner.PostAsync("/api/v1/billing/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 6. Histórico: o que já foi processado, do mais novo para o mais antigo.
        using var history = await (await owner.GetAsync("/api/v1/billing/history")).ReadJsonAsync();
        var events = history.Data().GetProperty("events").EnumerateArray().ToList();
        events.Select(e => e.GetProperty("type").GetString()).ShouldBe(["subscription_canceled", "subscription_activated", "subscription_activated"]);
        events[1].GetProperty("amountCents").GetInt64().ShouldBe(24_900);
        events[2].GetProperty("amountCents").GetInt64().ShouldBe(7_900);
    }

    [Fact]
    public async Task Failed_charge_starts_the_grace_period_and_recovery_ends_it()
    {
        var gateway = new FakePlatformSubscriptionGateway();
        using var api = factory.WithBilling(gateway);
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = api.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "pro" });
        var id = gateway.Subscriptions.Keys.Single();
        gateway.SetStatus(id, "authorized");
        await Webhook(api.CreateClient(), id);

        gateway.SetStatus(id, "paused");
        await Webhook(api.CreateClient(), id);
        await Webhook(api.CreateClient(), id); // repetição não duplica o evento

        using (var pastDue = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            // O plano pago continua valendo na carência: um cartão vencido não derruba a loja.
            pastDue.Data().GetProperty("effectivePlan").GetString().ShouldBe("pro");
            pastDue.Data().GetProperty("pastDueSince").GetString().ShouldNotBeNull();
            pastDue.Data().GetProperty("graceDaysLeft").GetInt32().ShouldBe(7);
        }

        gateway.SetStatus(id, "authorized");
        await Webhook(api.CreateClient(), id);

        using (var recovered = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync())
        {
            recovered.Data().GetProperty("pastDueSince").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }

        using var history = await (await owner.GetAsync("/api/v1/billing/history")).ReadJsonAsync();
        history.Data().GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString())
            .ShouldBe(["payment_recovered", "payment_failed", "subscription_activated"]);
    }

    [Fact]
    public async Task Gateway_refusal_on_change_keeps_the_current_plan()
    {
        var gateway = new FakePlatformSubscriptionGateway();
        using var api = factory.WithBilling(gateway);
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = api.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "essential" });
        var id = gateway.Subscriptions.Keys.Single();
        gateway.SetStatus(id, "authorized");
        await Webhook(api.CreateClient(), id);

        gateway.FailUpdates = true;
        var refused = await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "pro" });
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var body = await refused.ReadJsonAsync())
        {
            body.ErrorBody().GetProperty("message").GetString().ShouldBe("Cartão recusado.");
        }

        gateway.FailUpdates = false;
        gateway.FailCancels = true;
        (await owner.PostAsync("/api/v1/billing/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var status = await (await owner.GetAsync("/api/v1/billing/status")).ReadJsonAsync();
        status.Data().GetProperty("plan").GetString().ShouldBe("essential");
    }

    [Fact]
    public async Task Downgrade_deactivates_excess_products_and_turns_the_gateway_off()
    {
        var gateway = new FakePlatformSubscriptionGateway();
        using var api = factory.WithBilling(gateway);
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = api.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        await owner.PostAsJsonAsync("/api/v1/billing/upgrade", new { plan = "pro" });
        var id = gateway.Subscriptions.Keys.Single();
        gateway.SetStatus(id, "authorized");
        await Webhook(api.CreateClient(), id);

        // 27 produtos ativos (teto do grátis: 25) e gateway ligado (permitido só em plano pago).
        for (var i = 0; i < 27; i++)
        {
            await owner.CreateProductAsync($"Produto {i}");
        }

        (await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "mercadopago", mercadoPagoAccessToken = "APP_USR-token", pixKey = "chave@loja.com.br" }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        (await owner.PostAsync("/api/v1/billing/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var products = await (await owner.GetAsync("/api/v1/products?onlyActive=true&limit=100")).ReadJsonAsync();
        products.Data().GetProperty("products").GetArrayLength().ShouldBe(25);
        using var settings = await (await owner.GetAsync("/api/v1/settings/admin")).ReadJsonAsync();
        settings.Data().GetProperty("settings").GetProperty("paymentGateway").GetString().ShouldBe("none");
        settings.Data().GetProperty("settings").GetProperty("pixKey").GetString().ShouldBe("chave@loja.com.br"); // o Pix continua
    }

    [Fact]
    public async Task Webhook_always_answers_200_even_for_garbage()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.PostAsJsonAsync("/api/v1/billing/webhook", new { })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.PostAsJsonAsync("/api/v1/billing/webhook", new { type = "subscription_preapproval", data = new { id = "nao-existe" } })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.PostAsJsonAsync("/api/v1/billing/webhook", new { type = "payment", data = new { id = 7 } })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.PostAsync("/api/v1/billing/webhook", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // ── POST /storage/reserve e /storage/release ─────────────────────────

    [Fact]
    public async Task Storage_reserve_asks_for_a_seed_then_counts_atomically_against_the_plan_quota()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync(); // teste grátis = Pro = 5 GB
        const long Quota = 5L * 1024 * 1024 * 1024;

        using (var needsInit = await (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 1_000 })).ReadJsonAsync())
        {
            needsInit.Data().GetProperty("status").GetString().ShouldBe("needs-init");
            needsInit.Data().GetProperty("quotaBytes").GetInt64().ShouldBe(Quota);
        }

        using (var seeded = await (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 1_000, seedUsedBytes = 4_000 })).ReadJsonAsync())
        {
            seeded.Data().GetProperty("status").GetString().ShouldBe("ok");
            seeded.Data().GetProperty("usedBytes").GetInt64().ShouldBe(5_000);
        }

        // A semente vale UMA vez: uma segunda não sobrescreve o contador.
        using (var again = await (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 500, seedUsedBytes = 9 })).ReadJsonAsync())
        {
            again.Data().GetProperty("usedBytes").GetInt64().ShouldBe(5_500);
        }

        using (var released = await (await owner.PostAsJsonAsync("/api/v1/storage/release", new { bytes = 500 })).ReadJsonAsync())
        {
            released.Data().GetProperty("usedBytes").GetInt64().ShouldBe(5_000);
        }

        // Nunca desce abaixo de zero.
        using var floor = await (await owner.PostAsJsonAsync("/api/v1/storage/release", new { bytes = 60 * 1024 * 1024 })).ReadJsonAsync();
        floor.Data().GetProperty("usedBytes").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task Storage_reserve_refuses_what_does_not_fit_and_concurrent_uploads_cannot_exceed_the_quota()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();
        const long Quota = 5L * 1024 * 1024 * 1024;
        const long Chunk = 32L * 1024 * 1024;
        await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 1, seedUsedBytes = Quota - (Chunk * 3) - 1 });

        // 3 cabem (e o byte da semente), o resto estoura: mesmo disparados juntos.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var body = await (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = Chunk })).ReadJsonAsync();
            return body.Data().GetProperty("status").GetString();
        }));

        results.Count(r => r == "ok").ShouldBe(3);
        results.Count(r => r == "exceeded").ShouldBe(5);
    }

    [Fact]
    public async Task Storage_validates_input_and_is_restricted_to_owner_and_manager()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 0 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 65 * 1024 * 1024 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 10, seedUsedBytes = -1 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync("/api/v1/storage/release", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await owner.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email = $"c@{slug}.com.br", password = TestApi.StrongPassword, role = "caixa" });
        var cashier = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"c@{slug}.com.br"));
        (await cashier.PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 10 })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.ForStore(slug).PostAsJsonAsync("/api/v1/storage/reserve", new { bytes = 10 })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static Task<HttpResponseMessage> Webhook(HttpClient client, string subscriptionId) =>
        client.PostAsJsonAsync("/api/v1/billing/webhook", new { type = "subscription_preapproval", action = "updated", data = new { id = subscriptionId } });
}
