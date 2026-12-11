using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Fulfillments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Execução de pedidos: agendar, despachar, entregar e falhar, com tarefa de última milha e projeção no pedido.</summary>
[Collection(ApiCollection.Name)]
public sealed class FulfillmentTests(FlorunaApiFactory factory)
{
    private static string Url(string id, string suffix = "") => $"/api/v1/fulfillments/{id}{suffix}";

    private static async Task<string> NewFulfillmentAsync(StoreKit store, Guid? orderId = null, string method = "entrega")
    {
        var id = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            if (orderId is { } placed)
            {
                // O checkout já cria a execução do pedido; estes testes querem uma com promessa de entrega conhecida.
                db.Fulfillments.RemoveRange(await db.Fulfillments.Where(x => x.OrderId == placed).ToListAsync());
                await db.SaveChangesAsync();
            }

            var f = Fulfillment.CreateForOrder(tenant, orderId ?? Guid.NewGuid(), method, [new FulfillmentLine("p-1", "Buquê de rosas", 1)], new FulfillmentPromise("2030-05-12", "manha", "Centro", 1_200), DateTimeOffset.UtcNow);
            db.Fulfillments.Add(f);
            await db.SaveChangesAsync();
            id = f.Id;
        });
        return id.ToString();
    }

    private static Task<HttpResponseMessage> MoveAsync(HttpClient client, string id, string target, string key, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["targetState"] = target, ["idempotencyKey"] = key };
        foreach (var property in extra?.GetType().GetProperties() ?? [])
        {
            body[property.Name] = property.GetValue(extra);
        }

        return client.PatchAsJsonAsync(Url(id, "/state"), body);
    }

    private static async Task<string> OrderStatusAsync(StoreKit store, string orderId)
    {
        using var body = await store.GetJsonAsync($"/api/v1/orders/{orderId}");
        return body.Data().GetProperty("order").GetProperty("status").GetString()!;
    }

    [Fact]
    public async Task An_execution_is_scheduled_dispatched_and_delivered_and_the_order_follows()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (orderId, _) = await store.PlaceAsync(await store.ProductAsync());
        var id = await NewFulfillmentAsync(store, Guid.Parse(orderId));
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "confirmado" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "em_preparo" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Mover o PEDIDO para "em_preparo" já agendou a execução (gancho de sincronização, sem projetar de volta).
        using (var body = await store.GetJsonAsync(Url(id)))
        {
            var f = body.Data().GetProperty("fulfillment");
            f.GetProperty("state").GetString().ShouldBe("scheduled");
            f.GetProperty("version").GetInt32().ShouldBe(1);
            f.GetProperty("orderId").GetString().ShouldBe(orderId);
            f.GetProperty("promise").GetProperty("fee").GetInt64().ShouldBe(1_200);
            f.GetProperty("promise").GetProperty("zoneName").GetString().ShouldBe("Centro");
            f.GetProperty("lines")[0].GetProperty("name").GetString().ShouldBe("Buquê de rosas");
            f.GetProperty("scheduledFor").ValueKind.ShouldBe(JsonValueKind.String);
            f.GetProperty("dispatchedAt").ValueKind.ShouldBe(JsonValueKind.Null);
            f.TryGetProperty("tenantId", out _).ShouldBeFalse();
        }

        (await OrderStatusAsync(store, orderId)).ShouldBe("em_preparo");

        var dispatched = await MoveAsync(store.Admin, id, "out_for_delivery", "out-000001", new { courier = "Zé Entregador", trackingCode = "TRK-123" });
        dispatched.StatusCode.ShouldBe(HttpStatusCode.OK, await dispatched.Content.ReadAsStringAsync());
        (await OrderStatusAsync(store, orderId)).ShouldBe("em_entrega");

        using (var report = await store.GetJsonAsync(Url(id)))
        {
            report.Data().GetProperty("fulfillment").GetProperty("state").GetString().ShouldBe("out_for_delivery");
            var task = report.Data().GetProperty("deliveryTasks").EnumerateArray().ShouldHaveSingleItem();
            task.GetProperty("state").GetString().ShouldBe("open");
            task.GetProperty("courier").GetString().ShouldBe("Zé Entregador");
            task.GetProperty("trackingCode").GetString().ShouldBe("TRK-123");
            task.GetProperty("attempts").GetInt32().ShouldBe(0);
        }

        // Reenvio da mesma chave: devolve o estado atual e não move de novo.
        var replay = await MoveAsync(store.Admin, id, "out_for_delivery", "out-000001");
        replay.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var replayBody = await replay.ReadJsonAsync())
        {
            replayBody.Data().GetProperty("fulfillment").GetProperty("version").GetInt32().ShouldBe(2);
        }

        (await MoveAsync(store.Admin, id, "delivered", "deliver-001")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await OrderStatusAsync(store, orderId)).ShouldBe("entregue");
        using (var done = await store.GetJsonAsync(Url(id)))
        {
            done.Data().GetProperty("fulfillment").GetProperty("deliveredAt").ValueKind.ShouldBe(JsonValueKind.String);
            var task = done.Data().GetProperty("deliveryTasks")[0];
            task.GetProperty("state").GetString().ShouldBe("delivered");
            task.GetProperty("attempts").GetInt32().ShouldBe(1);
            task.GetProperty("lastAttemptAt").ValueKind.ShouldBe(JsonValueKind.String);
        }

        // Entregue é terminal.
        var late = await MoveAsync(store.Admin, id, "scheduled", "again-00001");
        late.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var error = await late.ReadJsonAsync();
        error.ErrorBody().GetProperty("code").GetString().ShouldBe("CONFLICT");
    }

    [Fact]
    public async Task A_failed_delivery_keeps_the_reason_and_can_be_scheduled_again()
    {
        var store = await StoreKit.CreateAsync(factory);
        var id = await NewFulfillmentAsync(store);
        (await MoveAsync(store.Admin, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await MoveAsync(store.Admin, id, "out_for_delivery", "out-000001")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var failed = await MoveAsync(store.Admin, id, "failed", "fail-000001", new { reason = "Ninguém em casa" });
        failed.StatusCode.ShouldBe(HttpStatusCode.OK, await failed.Content.ReadAsStringAsync());
        using (var body = await store.GetJsonAsync(Url(id)))
        {
            body.Data().GetProperty("fulfillment").GetProperty("failureReason").GetString().ShouldBe("Ninguém em casa");
            var task = body.Data().GetProperty("deliveryTasks")[0];
            task.GetProperty("state").GetString().ShouldBe("failed");
            task.GetProperty("failureReason").GetString().ShouldBe("Ninguém em casa");
        }

        (await MoveAsync(store.Admin, id, "scheduled", "sched-0002")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await MoveAsync(store.Admin, id, "out_for_delivery", "out-000002")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var second = await store.GetJsonAsync(Url(id));
        second.Data().GetProperty("deliveryTasks").GetArrayLength().ShouldBe(2); // a segunda tentativa não é um pedido novo
    }

    [Fact]
    public async Task Pickup_does_not_go_out_for_delivery_and_invalid_transitions_conflict()
    {
        var store = await StoreKit.CreateAsync(factory);
        var pickup = await NewFulfillmentAsync(store, method: "retirada");
        (await MoveAsync(store.Admin, pickup, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var refused = await MoveAsync(store.Admin, pickup, "out_for_delivery", "out-000001");
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await MoveAsync(store.Admin, pickup, "delivered", "deliver-001")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var fresh = await NewFulfillmentAsync(store);
        (await MoveAsync(store.Admin, fresh, "delivered", "deliver-002")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await MoveAsync(store.Admin, fresh, "unassigned", "unassign-01")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await MoveAsync(store.Admin, fresh, "scheduled", "sched-0003", new { expectedState = "failed" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await MoveAsync(store.Admin, fresh, "scheduled", "sched-0004", new { expectedState = "unassigned" })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_list_filters_by_state_and_bad_input_is_rejected_in_the_envelope()
    {
        var store = await StoreKit.CreateAsync(factory);
        var first = await NewFulfillmentAsync(store);
        var second = await NewFulfillmentAsync(store);
        (await MoveAsync(store.Admin, second, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (var all = await store.GetJsonAsync("/api/v1/fulfillments"))
        {
            all.Data().GetProperty("fulfillments").GetArrayLength().ShouldBe(2);
        }

        using (var scheduled = await store.GetJsonAsync("/api/v1/fulfillments?state=scheduled"))
        {
            scheduled.Data().GetProperty("fulfillments").EnumerateArray().Select(f => f.GetProperty("id").GetString()).ShouldBe([second]);
        }

        (await store.Admin.GetAsync("/api/v1/fulfillments?state=outro")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.GetAsync($"/api/v1/fulfillments/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        foreach (var body in new object[]
        {
            new { targetState = "voando", idempotencyKey = "chave-valida" },
            new { targetState = "scheduled", idempotencyKey = "curta" },
            new { targetState = "scheduled", idempotencyKey = "chave com espaço" },
            new { targetState = "scheduled", idempotencyKey = "chave-valida", trackingCode = "tem espaço" },
            new { idempotencyKey = "chave-valida" },
        })
        {
            var response = await store.Admin.PatchAsJsonAsync(Url(first, "/state"), body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using var error = await response.ReadJsonAsync();
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("VALIDATION_ERROR");
        }

        (await store.Admin.PatchAsJsonAsync(Url(Guid.NewGuid().ToString(), "/state"), new { targetState = "scheduled", idempotencyKey = "chave-valida" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_store_never_sees_or_moves_the_execution_and_non_admins_are_refused()
    {
        var owner = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var id = await NewFulfillmentAsync(owner);

        (await other.Admin.GetAsync(Url(id))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await MoveAsync(other.Admin, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var list = await other.GetJsonAsync("/api/v1/fulfillments"))
        {
            list.Data().GetProperty("fulfillments").GetArrayLength().ShouldBe(0);
        }

        (await owner.Shopper.GetAsync("/api/v1/fulfillments")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await MoveAsync(owner.Shopper, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var register = await owner.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email = $"c{Guid.NewGuid():N}@example.com", password = TestApi.StrongPassword });
        using var customerBody = await register.ReadJsonAsync();
        var customer = factory.ForStore(owner.Slug, customerBody.Data().GetProperty("accessToken").GetString()!);
        (await customer.GetAsync("/api/v1/fulfillments")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await MoveAsync(customer, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var email = $"u{Guid.NewGuid():N}@loja.com.br";
        (await owner.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email, password = TestApi.StrongPassword, role = "caixa" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        var cashier = factory.ForStore(owner.Slug, await factory.LoginStaffAsync(owner.Slug, email));
        (await cashier.GetAsync("/api/v1/fulfillments")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await MoveAsync(cashier, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Nada se moveu.
        using var untouched = await owner.GetJsonAsync(Url(id));
        untouched.Data().GetProperty("fulfillment").GetProperty("state").GetString().ShouldBe("unassigned");
    }

    [Fact]
    public async Task Transitions_leave_a_trail_and_only_the_first_use_of_a_key_counts()
    {
        var store = await StoreKit.CreateAsync(factory);
        var id = await NewFulfillmentAsync(store);
        (await MoveAsync(store.Admin, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await MoveAsync(store.Admin, id, "scheduled", "sched-0001")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var rows = new List<StateTransition>();
        await store.SeedAsync(async (db, _) => rows.AddRange(await db.StateTransitions.Where(t => t.AggregateId == id).ToListAsync()));
        var row = rows.ShouldHaveSingleItem();
        row.FromState.ShouldBe("unassigned");
        row.ToState.ShouldBe("scheduled");
        row.ActorType.ShouldBe("user");
        row.ContractVersion.ShouldBe("state-transition/v1");
    }

    [Fact]
    public async Task The_hooks_for_checkout_and_order_status_create_once_and_keep_the_execution_in_step()
    {
        var store = await StoreKit.CreateAsync(factory);
        var orderId = Guid.NewGuid();
        var lines = new[] { new FulfillmentLine("p-1", "Buquê", 1) };
        Guid created = Guid.Empty;
        bool moved = false, again = false, ignored = true;

        using (var scope = factory.Services.CreateScope())
        {
            var tenantId = new Floruna.SharedKernel.TenantId(store.TenantId);
            using var _ = scope.ServiceProvider.GetRequiredService<Floruna.Application.Abstractions.TenantContext>()
                .Enter(new Floruna.Application.Abstractions.ResolvedTenant(tenantId, store.Slug, Floruna.Domain.Platform.TenantStatus.Active, Floruna.Domain.Platform.TenantPlan.Free));
            var sender = scope.ServiceProvider.GetRequiredService<Floruna.Application.Messaging.ISender>();

            var first = await sender.Send(new Floruna.Application.Fulfillments.EnsureFulfillmentForOrderCommand(orderId, "entrega", lines, new FulfillmentPromise(null, null, null, 0)));
            var second = await sender.Send(new Floruna.Application.Fulfillments.EnsureFulfillmentForOrderCommand(orderId, "entrega", lines, null));
            first.IsSuccess.ShouldBeTrue();
            second.Value.Fulfillment.Id.ShouldBe(first.Value.Fulfillment.Id); // uma execução por pedido
            created = Guid.Parse(first.Value.Fulfillment.Id);

            moved = (await sender.Send(new Floruna.Application.Fulfillments.SyncFulfillmentWithOrderStatusCommand(orderId, "em_preparo"))).Value;
            again = (await sender.Send(new Floruna.Application.Fulfillments.SyncFulfillmentWithOrderStatusCommand(orderId, "em_preparo"))).Value;
            ignored = (await sender.Send(new Floruna.Application.Fulfillments.SyncFulfillmentWithOrderStatusCommand(orderId, "pendente"))).Value;
        }

        moved.ShouldBeTrue();
        again.ShouldBeFalse(); // já está em scheduled
        ignored.ShouldBeFalse(); // pedido pendente não tem equivalente na execução
        using var report = await store.GetJsonAsync(Url(created.ToString()));
        report.Data().GetProperty("fulfillment").GetProperty("state").GetString().ShouldBe("scheduled");
    }
}
