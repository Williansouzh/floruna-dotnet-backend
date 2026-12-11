using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Integrations;
using Floruna.Domain.Communications;
using Floruna.Domain.Integrations;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Integrations;
using Floruna.Infrastructure.Outbox;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Entrega de webhooks: assinatura HMAC, tentativas com backoff, saúde do endpoint e isolamento entre lojas. O HTTP é falso.</summary>
[Collection(ApiCollection.Name)]
public sealed class WebhookDispatchTests(FlorunaApiFactory factory)
{
    private FakeWebhookTransport Transport => factory.Services.GetRequiredService<FakeWebhookTransport>();

    private static string NewUrl() => $"https://hooks.parceiro.com.br/{Guid.NewGuid():N}";

    private static async Task<string> ConfigureAsync(StoreKit store, string url, params string[] events)
    {
        var response = await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookUrl = url, webhookActive = true, webhookEvents = events });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("secret").GetString()!;
    }

    private async Task DrainOutboxAsync()
    {
        var processor = factory.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }
    }

    private async Task<WebhookDelivery> DeliveryAsync(StoreKit store, string eventType)
    {
        WebhookDelivery? found = null;
        await store.SeedAsync(async (db, _) => found = await db.WebhookDeliveries.AsNoTracking().SingleAsync(d => d.EventType == eventType));
        return found!;
    }

    private async Task MakeDueAsync(StoreKit store)
    {
        await store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync("UPDATE webhook_deliveries SET next_attempt_at = now() - interval '1 second', lease_until = NULL WHERE state = 'failed' AND tenant_id = {0}", store.TenantId));
    }

    [Fact]
    public async Task A_placed_order_reaches_the_subscribed_endpoint_signed_with_the_store_secret()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        var secret = await ConfigureAsync(store, url, "order.created");

        var (orderId, _) = await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();

        var sent = Transport.To(url).ShouldHaveSingleItem();
        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(sent.Body)));
        sent.Headers["x-flora-signature"].ShouldBe(expected);
        sent.Headers["x-flora-event"].ShouldBe("order.created");
        sent.Headers["x-flora-attempt"].ShouldBe("1");
        sent.Headers["user-agent"].ShouldBe("FloraLis-Webhooks/1.0");
        using var body = JsonDocument.Parse(sent.Body);
        body.RootElement.GetProperty("event").GetString().ShouldBe("order.created");
        body.RootElement.GetProperty("id").GetString().ShouldBe(sent.Headers["x-flora-delivery"]);
        body.RootElement.GetProperty("data").GetProperty("orderId").GetString().ShouldBe(orderId);
        body.RootElement.GetProperty("data").GetProperty("total").GetInt64().ShouldBeGreaterThan(0);

        var delivery = await DeliveryAsync(store, "order.created");
        delivery.State.ShouldBe(DeliveryStates.Delivered);
        delivery.Attempts.ShouldBe(1);
        delivery.StatusCode.ShouldBe(200);
        await store.SeedAsync(async (db, _) =>
        {
            var attempt = await db.DeliveryAttempts.AsNoTracking().SingleAsync(a => a.TargetId == delivery.Id);
            attempt.Outcome.ShouldBe(AttemptOutcomes.Delivered);
            attempt.TargetType.ShouldBe(DeliveryTargets.Webhook);
        });

        using var integration = await store.GetJsonAsync("/api/v1/integrations");
        integration.Data().GetProperty("lastDeliveryAt").ValueKind.ShouldBe(JsonValueKind.String);
        integration.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
        integration.Data().GetProperty("lastDeliveryError").GetString().ShouldBe(string.Empty);
    }

    [Fact]
    public async Task Only_subscribed_events_of_this_store_are_delivered()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var other = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        var otherUrl = NewUrl();
        await ConfigureAsync(store, url, "payment.paid");
        await ConfigureAsync(other, otherUrl, "order.created", "order.placed");

        await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();

        Transport.To(url).ShouldBeEmpty();
        Transport.To(otherUrl).ShouldBeEmpty();
        await store.SeedAsync(async (db, _) => (await db.WebhookDeliveries.CountAsync()).ShouldBe(0));
    }

    [Fact]
    public async Task A_deactivated_webhook_receives_nothing()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await ConfigureAsync(store, url, "order.created");
        (await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookActive = false })).StatusCode.ShouldBe(HttpStatusCode.OK);

        await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();

        Transport.To(url).ShouldBeEmpty();
    }

    [Fact]
    public async Task Failures_back_off_mark_the_endpoint_failing_then_die_and_a_success_heals_it()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await ConfigureAsync(store, url, "order.created");
        var job = factory.Services.GetRequiredService<WebhookDispatchJob>();
        Transport.Responder = u => u.ToString() == url ? new WebhookTransportResponse(500, "  falhou\n feio  ") : new WebhookTransportResponse(200, "ok");
        try
        {
            await store.PlaceAsync(await store.ProductAsync());
            await DrainOutboxAsync();

            var first = await DeliveryAsync(store, "order.created");
            first.State.ShouldBe(DeliveryStates.Failed);
            first.Attempts.ShouldBe(1);
            first.StatusCode.ShouldBe(500);
            first.LastError.ShouldBe("HTTP 500: falhou feio");
            first.NextAttemptAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(20));

            // Ainda não venceu: o job não tenta.
            Transport.To(url).Count.ShouldBe(1);
            await job.RunOnceAsync(CancellationToken.None);
            Transport.To(url).Count.ShouldBe(1);

            using (var health = await store.GetJsonAsync("/api/v1/integrations"))
            {
                health.Data().GetProperty("lastDeliveryError").GetString().ShouldBe("HTTP 500: falhou feio");
                health.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
            }

            for (var attempt = 2; attempt <= 3; attempt++)
            {
                await MakeDueAsync(store);
                await job.RunOnceAsync(CancellationToken.None);
                Transport.To(url).Count.ShouldBe(attempt);
                Transport.To(url)[^1].Headers["x-flora-attempt"].ShouldBe(attempt.ToString());
            }

            using (var failing = await store.GetJsonAsync("/api/v1/integrations"))
            {
                failing.Data().GetProperty("endpointState").GetString().ShouldBe("failing");
            }

            // Backoff cresce: a 3ª falha espera 2 min (30 s · 2²).
            var third = await DeliveryAsync(store, "order.created");
            (third.NextAttemptAt - third.UpdatedAt).ShouldBe(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(1));

            for (var attempt = 4; attempt <= WebhookDelivery.MaxAttempts; attempt++)
            {
                await MakeDueAsync(store);
                await job.RunOnceAsync(CancellationToken.None);
            }

            var dead = await DeliveryAsync(store, "order.created");
            dead.State.ShouldBe(DeliveryStates.Dead);
            dead.Attempts.ShouldBe(WebhookDelivery.MaxAttempts);
            Transport.To(url).Count.ShouldBe(WebhookDelivery.MaxAttempts);

            // Morta não é mais tentada; o aviso de desistência vai para a outbox, sem virar webhook.
            await MakeDueAsync(store);
            await job.RunOnceAsync(CancellationToken.None);
            Transport.To(url).Count.ShouldBe(WebhookDelivery.MaxAttempts);
            await store.SeedAsync(async (db, _) =>
            {
                (await db.OutboxMessages.CountAsync(m => m.TenantId == store.TenantId && m.Type.EndsWith(nameof(WebhookDeadLettered)))).ShouldBe(1);
                (await db.DeliveryAttempts.CountAsync(a => a.TargetId == dead.Id && a.Outcome == AttemptOutcomes.Failed)).ShouldBe(WebhookDelivery.MaxAttempts);
            });
            await DrainOutboxAsync();
            Transport.To(url).Count.ShouldBe(WebhookDelivery.MaxAttempts);

            // Um evento novo com o endpoint de volta cura a saúde.
            Transport.Responder = _ => new WebhookTransportResponse(204, string.Empty);
            await store.PlaceAsync(await store.ProductAsync());
            await DrainOutboxAsync();
            using var healed = await store.GetJsonAsync("/api/v1/integrations");
            healed.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
            healed.Data().GetProperty("lastDeliveryError").GetString().ShouldBe(string.Empty);
        }
        finally
        {
            Transport.Responder = _ => new WebhookTransportResponse(200, "ok");
        }
    }

    [Fact]
    public async Task A_transport_failure_is_a_failed_attempt_and_never_breaks_the_event()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await ConfigureAsync(store, url, "order.created");
        Transport.Responder = u => u.ToString() == url ? throw new HttpRequestException("conexão recusada com Bearer abc123") : new WebhookTransportResponse(200, "ok");
        try
        {
            await store.PlaceAsync(await store.ProductAsync());
            await DrainOutboxAsync();
        }
        finally
        {
            Transport.Responder = _ => new WebhookTransportResponse(200, "ok");
        }

        var delivery = await DeliveryAsync(store, "order.created");
        delivery.State.ShouldBe(DeliveryStates.Failed);
        delivery.LastError.ShouldBe("conexão recusada com Bearer [redacted]");
        delivery.StatusCode.ShouldBeNull();
        await store.SeedAsync(async (db, _) => (await db.OutboxMessages.CountAsync(m => m.TenantId == store.TenantId && m.State == OutboxState.Dead)).ShouldBe(0));
    }

    [Fact]
    public async Task The_url_policy_is_checked_again_at_delivery_time()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await ConfigureAsync(store, url, "order.created");
        // Alguém contorna a configuração e grava um endereço interno direto no banco.
        await store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync("UPDATE webhook_subscriptions SET url = 'https://169.254.169.254/latest' WHERE url = {0}", url));
        var danger = new Uri("https://169.254.169.254/latest").ToString();

        await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();

        Transport.To(danger).ShouldBeEmpty();
        var delivery = await DeliveryAsync(store, "order.created");
        delivery.State.ShouldBe(DeliveryStates.Failed);
        delivery.LastError.ShouldBe("Endereço privado não é permitido.");
    }

    [Fact]
    public async Task A_delivery_whose_subscription_was_deactivated_dies_without_calling_out()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var url = NewUrl();
        await ConfigureAsync(store, url, "order.created");
        Transport.Responder = u => u.ToString() == url ? new WebhookTransportResponse(503, "fora") : new WebhookTransportResponse(200, "ok");
        try
        {
            await store.PlaceAsync(await store.ProductAsync());
            await DrainOutboxAsync();
        }
        finally
        {
            Transport.Responder = _ => new WebhookTransportResponse(200, "ok");
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/integrations", new { webhookActive = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await MakeDueAsync(store);
        await factory.Services.GetRequiredService<WebhookDispatchJob>().RunOnceAsync(CancellationToken.None);

        Transport.To(url).Count.ShouldBe(1);
        (await DeliveryAsync(store, "order.created")).State.ShouldBe(DeliveryStates.Dead);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("192.168.0.9", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Only_public_addresses_are_connectable(string address, bool expected) =>
        HttpWebhookTransport.IsPublic(IPAddress.Parse(address)).ShouldBe(expected);
}
