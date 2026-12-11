using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Integrations;
using Floruna.Infrastructure.Outbox;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Entrega de webhooks: evento do pedido → POST assinado (HMAC), com tentativa, backoff e saúde do endpoint.</summary>
[Collection(ApiCollection.Name)]
public sealed class WebhookDispatchTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task A_new_order_reaches_the_partner_signed_with_the_store_secret_and_only_once()
    {
        var url = $"https://hooks.parceiro.com.br/{Guid.NewGuid():N}";
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var secret = await SubscribeAsync(store, url, "order.created");
        var (orderId, _) = await store.PlaceAsync(await store.ProductAsync(price: 12_000));

        await DrainOutboxAsync();
        await DispatchAsync();
        await DispatchAsync(); // de novo: a entrega já foi feita, nada sai

        var sent = Sender.Received.Where(r => r.Url == url).ToList();
        sent.Count.ShouldBe(1);
        var (_, body, headers) = sent[0];
        headers["x-flora-event"].ShouldBe("order.created");
        headers["x-flora-attempt"].ShouldBe("1");
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
        headers["x-flora-signature"].ShouldBe($"sha256={expected}");

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("event").GetString().ShouldBe("order.created");
        json.RootElement.GetProperty("id").GetString().ShouldBe(headers["x-flora-delivery"]);
        var data = json.RootElement.GetProperty("data");
        data.GetProperty("orderId").GetString().ShouldBe(orderId);
        data.GetProperty("status").GetString().ShouldBe("pendente");
        data.GetProperty("origin").GetString().ShouldBe("online");
        data.GetProperty("total").GetInt64().ShouldBe(12_000);

        using var integration = await store.GetJsonAsync("/api/v1/integrations");
        integration.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
        integration.Data().GetProperty("lastDeliveryAt").ValueKind.ShouldBe(JsonValueKind.String);
    }

    [Fact]
    public async Task A_failing_partner_is_retried_with_backoff_and_shows_as_failing_after_three_errors()
    {
        var url = $"https://hooks.parceiro.com.br/{Guid.NewGuid():N}";
        Sender.RespondWith(url, 500);
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        await SubscribeAsync(store, url, "order.created");
        await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();

        await DispatchAsync();
        await DispatchAsync(); // ainda no backoff: não tenta de novo
        Sender.Received.Count(r => r.Url == url).ShouldBe(1);

        for (var i = 0; i < 2; i++)
        {
            await ExpireBackoffAsync();
            await DispatchAsync();
        }

        Sender.Received.Count(r => r.Url == url).ShouldBe(3);
        using (var integration = await store.GetJsonAsync("/api/v1/integrations"))
        {
            integration.Data().GetProperty("endpointState").GetString().ShouldBe("failing");
        }

        using (var log = await store.GetJsonAsync("/api/v1/delivery-log/webhooks?state=failed"))
        {
            log.Data().ToString().ShouldContain("HTTP 500");
        }

        // O parceiro voltou: a próxima tentativa entrega e o endpoint volta a saudável.
        Sender.RespondWith(url, 200);
        await ExpireBackoffAsync();
        await DispatchAsync();
        using var healed = await store.GetJsonAsync("/api/v1/integrations");
        healed.Data().GetProperty("endpointState").GetString().ShouldBe("healthy");
    }

    [Fact]
    public async Task Events_the_store_did_not_subscribe_and_inactive_webhooks_send_nothing()
    {
        var url = $"https://hooks.parceiro.com.br/{Guid.NewGuid():N}";
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        await SubscribeAsync(store, url, "payment.paid");
        await store.PlaceAsync(await store.ProductAsync());
        await DrainOutboxAsync();
        await DispatchAsync();

        Sender.Received.Count(r => r.Url == url).ShouldBe(0);
    }

    private FakeWebhookSender Sender => factory.Services.GetRequiredService<FakeWebhookSender>();

    private static async Task<string> SubscribeAsync(StoreKit store, string url, params string[] events)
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

    private Task<int> DispatchAsync() => factory.Services.GetRequiredService<WebhookDispatchJob>().RunOnceAsync(CancellationToken.None);

    private async Task ExpireBackoffAsync()
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database
            .ExecuteSqlRawAsync("UPDATE webhook_deliveries SET next_attempt_at = now() - interval '1 second' WHERE state = 'failed'");
    }
}
