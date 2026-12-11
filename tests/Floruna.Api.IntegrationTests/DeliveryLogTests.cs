using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Communications;

namespace Floruna.Api.IntegrationTests;

/// <summary>Diagnóstico de entrega: mensagens ao cliente, webhooks e tentativas, sempre dentro da loja.</summary>
[Collection(ApiCollection.Name)]
public sealed class DeliveryLogTests(FlorunaApiFactory factory)
{
    private static async Task<(Guid Order, Guid Sent, Guid Dead, Guid Hook)> SeedAsync(StoreKit store)
    {
        var order = Guid.NewGuid();
        Guid sent = Guid.Empty, dead = Guid.Empty, hook = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            var now = DateTimeOffset.UtcNow;
            var first = Notification.Create(tenant, "order.placed", order, "order_received", 1, "Pedido recebido", "an***@gmail.com", "{\"status\":\"pendente\"}", $"order.placed:{order}", now.AddMinutes(-2));
            var second = Notification.Create(tenant, "order.status_changed", Guid.NewGuid(), "order_status", 3, "Seu pedido saiu", "jo***@gmail.com", "{}", $"order.status:{Guid.NewGuid()}", now.AddMinutes(-1));
            var delivery = WebhookDelivery.Create(tenant, Guid.NewGuid(), "order.placed", "evt-1", "{\"orderId\":\"x\"}", now.AddMinutes(-2));
            var other = WebhookDelivery.Create(tenant, Guid.NewGuid(), "payment.confirmed", "evt-2", "{}", now.AddMinutes(-1));
            db.Notifications.AddRange(first, second);
            db.WebhookDeliveries.AddRange(delivery, other);
            db.DeliveryAttempts.AddRange(
                DeliveryAttempt.Record(tenant, DeliveryTargets.Notification, first.Id, 2, AttemptOutcomes.Delivered, null, "ok", 80, now),
                DeliveryAttempt.Record(tenant, DeliveryTargets.Notification, first.Id, 1, AttemptOutcomes.Failed, null, "SMTP 421", 120, now.AddMinutes(-1)),
                DeliveryAttempt.Record(tenant, DeliveryTargets.Webhook, delivery.Id, 1, AttemptOutcomes.Failed, 502, "bad gateway", 300, now));
            await db.SaveChangesAsync();
            sent = first.Id;
            dead = second.Id;
            hook = delivery.Id;
        });
        return (order, sent, dead, hook);
    }

    [Fact]
    public async Task Notifications_are_listed_newest_first_with_filters_and_a_limit()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (order, sent, dead, _) = await SeedAsync(store);

        using (var all = await store.GetJsonAsync("/api/v1/delivery-log/notifications"))
        {
            var items = all.Data().GetProperty("notifications").EnumerateArray().ToList();
            items.Select(i => i.GetProperty("id").GetString()).ShouldBe([dead.ToString(), sent.ToString()]);
            var first = items[1];
            first.GetProperty("recipientMasked").GetString().ShouldBe("an***@gmail.com");
            first.GetProperty("state").GetString().ShouldBe("pending");
            first.GetProperty("channel").GetString().ShouldBe("email");
            first.GetProperty("aggregateType").GetString().ShouldBe("order");
            first.GetProperty("aggregateId").GetString().ShouldBe(order.ToString());
            first.GetProperty("context").GetProperty("status").GetString().ShouldBe("pendente");
            first.GetProperty("templateVersion").GetInt32().ShouldBe(1);
            first.GetProperty("deliveredAt").ValueKind.ShouldBe(JsonValueKind.Null);
            first.TryGetProperty("tenantId", out _).ShouldBeFalse();
        }

        using (var byOrder = await store.GetJsonAsync($"/api/v1/delivery-log/notifications?orderId={order}"))
        {
            byOrder.Data().GetProperty("notifications").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldBe([sent.ToString()]);
        }

        using (var none = await store.GetJsonAsync("/api/v1/delivery-log/notifications?state=dead"))
        {
            none.Data().GetProperty("notifications").GetArrayLength().ShouldBe(0);
        }

        using (var one = await store.GetJsonAsync("/api/v1/delivery-log/notifications?limit=1"))
        {
            one.Data().GetProperty("notifications").GetArrayLength().ShouldBe(1);
        }

        using (var unknown = await store.GetJsonAsync("/api/v1/delivery-log/notifications?orderId=nao-e-id"))
        {
            unknown.Data().GetProperty("notifications").GetArrayLength().ShouldBe(0);
        }

        foreach (var bad in new[] { "state=lost", "limit=0", "limit=201", "limit=abc" })
        {
            var response = await store.Admin.GetAsync($"/api/v1/delivery-log/notifications?{bad}");
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, bad);
            using var error = await response.ReadJsonAsync();
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("VALIDATION_ERROR");
        }
    }

    [Fact]
    public async Task Attempts_come_oldest_first_and_webhooks_filter_by_event_and_state()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (_, sent, dead, hook) = await SeedAsync(store);

        using (var attempts = await store.GetJsonAsync($"/api/v1/delivery-log/notifications/{sent}/attempts"))
        {
            var list = attempts.Data().GetProperty("deliveryAttempts").EnumerateArray().ToList();
            list.Select(a => a.GetProperty("attempt").GetInt32()).ShouldBe([1, 2]);
            list[0].GetProperty("outcome").GetString().ShouldBe("failed");
            list[0].GetProperty("detail").GetString().ShouldBe("SMTP 421");
            list[0].GetProperty("targetType").GetString().ShouldBe("notification");
            list[0].GetProperty("durationMs").GetInt32().ShouldBe(120);
        }

        using (var empty = await store.GetJsonAsync($"/api/v1/delivery-log/notifications/{dead}/attempts"))
        {
            empty.Data().GetProperty("deliveryAttempts").GetArrayLength().ShouldBe(0);
        }

        using (var webhookAttempts = await store.GetJsonAsync($"/api/v1/delivery-log/webhooks/{hook}/attempts"))
        {
            var attempt = webhookAttempts.Data().GetProperty("deliveryAttempts").EnumerateArray().ShouldHaveSingleItem();
            attempt.GetProperty("statusCode").GetInt32().ShouldBe(502);
        }

        // Tentativa de webhook não aparece como de notificação, mesmo com o mesmo id.
        using (var crossed = await store.GetJsonAsync($"/api/v1/delivery-log/notifications/{hook}/attempts"))
        {
            crossed.Data().GetProperty("deliveryAttempts").GetArrayLength().ShouldBe(0);
        }

        using (var notAnId = await store.GetJsonAsync("/api/v1/delivery-log/webhooks/xyz/attempts"))
        {
            notAnId.Data().GetProperty("deliveryAttempts").GetArrayLength().ShouldBe(0);
        }

        using (var all = await store.GetJsonAsync("/api/v1/delivery-log/webhooks"))
        {
            var items = all.Data().GetProperty("webhookDeliveries").EnumerateArray().ToList();
            items.Select(i => i.GetProperty("eventType").GetString()).ShouldBe(["payment.confirmed", "order.placed"]);
            items[1].GetProperty("payload").GetProperty("orderId").GetString().ShouldBe("x");
            items[1].GetProperty("eventId").GetString().ShouldBe("evt-1");
            items[1].GetProperty("statusCode").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        using (var byEvent = await store.GetJsonAsync("/api/v1/delivery-log/webhooks?eventType=order.placed&state=pending&limit=5"))
        {
            byEvent.Data().GetProperty("webhookDeliveries").GetArrayLength().ShouldBe(1);
        }

        (await store.Admin.GetAsync("/api/v1/delivery-log/webhooks?state=nope")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Another_store_sees_nothing_and_non_admins_are_refused()
    {
        var owner = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var (_, sent, _, hook) = await SeedAsync(owner);

        foreach (var path in new[] { "/api/v1/delivery-log/notifications", "/api/v1/delivery-log/webhooks" })
        {
            using var body = await other.GetJsonAsync(path);
            body.Data().EnumerateObject().Single().Value.GetArrayLength().ShouldBe(0);
        }

        foreach (var path in new[] { $"/api/v1/delivery-log/notifications/{sent}/attempts", $"/api/v1/delivery-log/webhooks/{hook}/attempts" })
        {
            using var body = await other.GetJsonAsync(path);
            body.Data().GetProperty("deliveryAttempts").GetArrayLength().ShouldBe(0);
        }

        var paths = new[] { "/api/v1/delivery-log/notifications", "/api/v1/delivery-log/webhooks", $"/api/v1/delivery-log/notifications/{sent}/attempts", $"/api/v1/delivery-log/webhooks/{hook}/attempts" };
        var register = await owner.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email = $"c{Guid.NewGuid():N}@example.com", password = TestApi.StrongPassword });
        using var customerBody = await register.ReadJsonAsync();
        var customer = factory.ForStore(owner.Slug, customerBody.Data().GetProperty("accessToken").GetString()!);
        var email = $"u{Guid.NewGuid():N}@loja.com.br";
        (await owner.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email, password = TestApi.StrongPassword, role = "caixa" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        var cashier = factory.ForStore(owner.Slug, await factory.LoginStaffAsync(owner.Slug, email));

        foreach (var path in paths)
        {
            (await owner.Shopper.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
            (await customer.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
            (await cashier.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
            (await owner.Admin.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.OK, path);
        }
    }
}
