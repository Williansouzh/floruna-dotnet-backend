using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Api.IntegrationTests;

/// <summary>Bancada de montagem: fila, separação de material (reserva), consumo FEFO com custo real e perdas.</summary>
[Collection(ApiCollection.Name)]
public sealed class AssemblyJobTests(FlorunaApiFactory factory)
{
    private static string Url(Guid job, string? suffix = null) => $"/api/v1/assembly-jobs/{job}{suffix}";

    private static async Task<JsonDocument> PostAsync(HttpClient client, string url, HttpStatusCode expected, object? body = null)
    {
        var response = body is null ? await client.PostAsync(url, null) : await client.PostAsJsonAsync(url, body);
        response.StatusCode.ShouldBe(expected, await response.Content.ReadAsStringAsync());
        return await response.ReadJsonAsync();
    }

    private static async Task<string> StateOfAsync(StoreKit store, Guid job)
    {
        using var body = await store.GetJsonAsync(Url(job));
        return body.Data().GetProperty("assemblyJob").GetProperty("state").GetString()!;
    }

    private async Task<int> RemainingAsync(StoreKit store, Guid item)
    {
        var remaining = 0;
        await store.SeedAsync(async (db, _) => remaining = await db.InventoryLots.Where(l => l.InventoryItemId == item).SumAsync(l => l.Remaining));
        return remaining;
    }

    [Fact]
    public async Task A_job_is_allocated_assembled_consumed_by_fefo_and_its_waste_is_recorded_once()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 30, unitCostCents: 150);
        var job = await store.JobAsync(2, "2030-05-12", (rose, 12, 10, true)); // 12 * 1,1 * 2 = 26,4 -> reserva 27

        using (var allocated = await PostAsync(store.Admin, Url(job, "/allocate"), HttpStatusCode.Created))
        {
            var data = allocated.Data().GetProperty("assemblyJob");
            data.GetProperty("state").GetString().ShouldBe("allocated");
            data.GetProperty("version").GetInt32().ShouldBe(1);
            data.GetProperty("allocatedAt").ValueKind.ShouldBe(JsonValueKind.String);
            data.GetProperty("lines")[0].GetProperty("quantityPerUnit").GetDecimal().ShouldBe(12m);
        }

        // Separar não é gastar: o lote continua cheio, mas só sobra 3 de saldo projetado.
        (await RemainingAsync(store, rose)).ShouldBe(30);
        (await PostAsync(store.Admin, Url(job, "/consume"), HttpStatusCode.Conflict)).ErrorBody().GetProperty("code").GetString().ShouldBe("CONFLICT");
        (await PostAsync(store.Admin, Url(job, "/allocate"), HttpStatusCode.Conflict)).Dispose(); // já separado

        (await store.Admin.PatchAsJsonAsync(Url(job, "/state"), new { targetState = "assembling" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (var consumed = await PostAsync(store.Admin, Url(job, "/consume"), HttpStatusCode.Created))
        {
            consumed.Data().GetProperty("consumed").GetInt32().ShouldBe(27);
            consumed.Data().GetProperty("totalCost").GetInt64().ShouldBe(27 * 150);
            consumed.Data().GetProperty("assemblyJob").GetProperty("id").GetString().ShouldBe(job.ToString());
        }

        using (var again = await PostAsync(store.Admin, Url(job, "/consume"), HttpStatusCode.Created))
        {
            again.Data().GetProperty("consumed").GetInt32().ShouldBe(0); // reenviar não gasta duas vezes
        }

        (await RemainingAsync(store, rose)).ShouldBe(3);

        var waste = new { inventoryItemId = rose, quantity = 2, reason = "quebra", note = "caiu no chão", idempotencyKey = "waste-key-0001" };
        string wasteId;
        using (var recorded = await PostAsync(store.Admin, Url(job, "/waste"), HttpStatusCode.Created, waste))
        {
            var record = recorded.Data().GetProperty("wasteRecord");
            record.GetProperty("quantity").GetInt32().ShouldBe(2);
            record.GetProperty("totalCost").GetInt64().ShouldBe(300);
            record.GetProperty("reason").GetString().ShouldBe("quebra");
            record.GetProperty("jobId").GetString().ShouldBe(job.ToString());
            wasteId = record.GetProperty("id").GetString()!;
        }

        using (var replay = await PostAsync(store.Admin, Url(job, "/waste"), HttpStatusCode.Created, waste))
        {
            replay.Data().GetProperty("wasteRecord").GetProperty("id").GetString().ShouldBe(wasteId);
        }

        (await RemainingAsync(store, rose)).ShouldBe(1); // a perda baixou uma vez só
        (await PostAsync(store.Admin, Url(job, "/waste"), HttpStatusCode.Conflict, new { inventoryItemId = rose, quantity = 5, reason = "murcha", idempotencyKey = "waste-key-0002" })).Dispose();
        (await RemainingAsync(store, rose)).ShouldBe(1);

        using var report = await store.GetJsonAsync(Url(job));
        report.Data().GetProperty("materialAllocations")[0].GetProperty("state").GetString().ShouldBe("consumed");
        report.Data().GetProperty("materialConsumptions")[0].GetProperty("expectedQuantity").GetDecimal().ShouldBe(26.4m);
        report.Data().GetProperty("materialConsumptions")[0].GetProperty("quantity").GetInt32().ShouldBe(27);
        report.Data().GetProperty("wasteRecords").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Missing_required_material_blocks_the_job_and_allocating_again_recovers_it()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 5);
        var ribbon = await store.MaterialAsync(); // sem saldo, mas opcional
        var job = await store.JobAsync(1, null, (rose, 12, 0, true), (ribbon, 1, 0, false));

        using (var blocked = await PostAsync(store.Admin, Url(job, "/allocate"), HttpStatusCode.Created))
        {
            var data = blocked.Data().GetProperty("assemblyJob");
            data.GetProperty("state").GetString().ShouldBe("blocked");
            data.GetProperty("blockedReason").GetString().ShouldBe("sem material para 1 insumo(s) obrigatório(s)");
        }

        await store.SeedAsync(async (db, tenant) =>
        {
            db.InventoryLots.Add(Floruna.Domain.Inventory.InventoryLot.Receive(tenant, rose, 20, null, 100, DateTimeOffset.UtcNow).Value);
            await db.SaveChangesAsync();
        });

        using (var recovered = await PostAsync(store.Admin, Url(job, "/allocate"), HttpStatusCode.Created))
        {
            var data = recovered.Data().GetProperty("assemblyJob");
            data.GetProperty("state").GetString().ShouldBe("allocated"); // o item opcional sem saldo não bloqueia
            data.GetProperty("blockedReason").GetString().ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Two_jobs_cannot_reserve_the_same_material_twice()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var first = await store.JobAsync(1, null, (rose, 8, 0, true));
        var second = await store.JobAsync(1, null, (rose, 8, 0, true));

        var results = await Task.WhenAll(
            store.Admin.PostAsync(Url(first, "/allocate"), null), store.Admin.PostAsync(Url(second, "/allocate"), null));

        results.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Created);
        new[] { await StateOfAsync(store, first), await StateOfAsync(store, second) }.Order().ShouldBe(["allocated", "blocked"]);
    }

    [Fact]
    public async Task Operator_transitions_follow_the_queue_and_cancelling_returns_the_material()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var first = await store.JobAsync(1, null, (rose, 8, 0, true));
        var second = await store.JobAsync(1, null, (rose, 8, 0, true));
        (await PostAsync(store.Admin, Url(first, "/allocate"), HttpStatusCode.Created)).Dispose();

        async Task<HttpStatusCode> PatchAsync(Guid job, object body) => (await store.Admin.PatchAsJsonAsync(Url(job, "/state"), body)).StatusCode;

        (await PatchAsync(second, new { targetState = "ready" })).ShouldBe(HttpStatusCode.Conflict); // pulou etapas
        (await PatchAsync(second, new { targetState = "planned" })).ShouldBe(HttpStatusCode.BadRequest); // não é comando de operador
        (await PatchAsync(second, new { })).ShouldBe(HttpStatusCode.BadRequest);
        (await PatchAsync(second, new { targetState = "blocked", reason = new string('x', 301) })).ShouldBe(HttpStatusCode.BadRequest);
        (await PatchAsync(first, new { targetState = "assembling" })).ShouldBe(HttpStatusCode.OK);
        (await PatchAsync(first, new { targetState = "ready" })).ShouldBe(HttpStatusCode.OK);
        (await PatchAsync(first, new { targetState = "cancelled" })).ShouldBe(HttpStatusCode.Conflict); // pronto não cancela

        // O segundo não cabe enquanto o primeiro segura o material; cancelar o primeiro (outro job) devolve.
        var third = await store.JobAsync(1, null, (rose, 8, 0, true));
        (await PostAsync(store.Admin, Url(third, "/allocate"), HttpStatusCode.Created)).Dispose();
        (await StateOfAsync(store, third)).ShouldBe("blocked");
        (await PatchAsync(third, new { targetState = "cancelled" })).ShouldBe(HttpStatusCode.OK);
        (await PatchAsync(third, new { targetState = "cancelled" })).ShouldBe(HttpStatusCode.OK); // repetir é no-op

        using var report = await store.GetJsonAsync(Url(first));
        report.Data().GetProperty("assemblyJob").GetProperty("readyAt").ValueKind.ShouldBe(JsonValueKind.String);

        (await PatchAsync(Guid.NewGuid(), new { targetState = "assembling" })).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cancelling_an_allocated_job_frees_its_reservation_for_the_next_one()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var first = await store.JobAsync(1, null, (rose, 8, 0, true));
        var second = await store.JobAsync(1, null, (rose, 8, 0, true));
        (await PostAsync(store.Admin, Url(first, "/allocate"), HttpStatusCode.Created)).Dispose();
        (await store.Admin.PatchAsJsonAsync(Url(first, "/state"), new { targetState = "cancelled" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await PostAsync(store.Admin, Url(second, "/allocate"), HttpStatusCode.Created)).Dispose();

        (await StateOfAsync(store, second)).ShouldBe("allocated");
        using var report = await store.GetJsonAsync(Url(first));
        report.Data().GetProperty("materialAllocations")[0].GetProperty("state").GetString().ShouldBe("released");
    }

    [Fact]
    public async Task The_queue_is_filtered_and_ordered_by_due_date()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 100);
        var later = await store.JobAsync(1, "2030-06-02", (rose, 1, 0, true));
        var sooner = await store.JobAsync(1, "2030-06-01", (rose, 1, 0, true));
        var undated = await store.JobAsync(1, null, (rose, 1, 0, true));
        (await PostAsync(store.Admin, Url(later, "/allocate"), HttpStatusCode.Created)).Dispose();

        using (var all = await store.GetJsonAsync("/api/v1/assembly-jobs"))
        {
            all.Data().GetProperty("assemblyJobs").EnumerateArray().Select(j => j.GetProperty("id").GetString())
                .ShouldBe([undated.ToString(), sooner.ToString(), later.ToString()]); // sem data primeiro, como no Nest
        }

        using (var byState = await store.GetJsonAsync("/api/v1/assembly-jobs?state=allocated"))
        {
            byState.Data().GetProperty("assemblyJobs").GetArrayLength().ShouldBe(1);
        }

        using (var byDate = await store.GetJsonAsync("/api/v1/assembly-jobs?dueDate=2030-06-01"))
        {
            byDate.Data().GetProperty("assemblyJobs")[0].GetProperty("id").GetString().ShouldBe(sooner.ToString());
        }

        (await store.Admin.GetAsync("/api/v1/assembly-jobs?state=nada")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.GetAsync("/api/v1/assembly-jobs?dueDate=12/05/2030")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Waste_validates_its_body()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var job = await store.JobAsync(1, null, (rose, 1, 0, true));

        async Task<HttpStatusCode> WasteAsync(object body) => (await store.Admin.PostAsJsonAsync(Url(job, "/waste"), body)).StatusCode;

        (await WasteAsync(new { inventoryItemId = rose, quantity = 1, reason = "outro", idempotencyKey = "curta" })).ShouldBe(HttpStatusCode.BadRequest);
        (await WasteAsync(new { inventoryItemId = rose, quantity = 1, reason = "roubo", idempotencyKey = "chave-valida-1" })).ShouldBe(HttpStatusCode.BadRequest);
        (await WasteAsync(new { inventoryItemId = rose, quantity = 0, reason = "outro", idempotencyKey = "chave-valida-1" })).ShouldBe(HttpStatusCode.BadRequest);
        (await WasteAsync(new { inventoryItemId = "nao-e-id", quantity = 1, reason = "outro", idempotencyKey = "chave-valida-1" })).ShouldBe(HttpStatusCode.BadRequest);
        (await WasteAsync(new { inventoryItemId = rose, quantity = 1, reason = "outro", idempotencyKey = "chave inválida!" })).ShouldBe(HttpStatusCode.BadRequest);
        (await WasteAsync(new { inventoryItemId = rose, quantity = 1.2, reason = "outro", idempotencyKey = "chave-valida-1" })).ShouldBe(HttpStatusCode.Created); // arredonda para 2
        (await RemainingAsync(store, rose)).ShouldBe(8);
    }

    [Fact]
    public async Task Jobs_belong_to_the_store()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var job = await store.JobAsync(1, null, (rose, 1, 0, true));

        var other = await StoreKit.CreateAsync(factory);
        (await other.Admin.GetAsync(Url(job))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PostAsync(Url(job, "/allocate"), null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PostAsync(Url(job, "/consume"), null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PatchAsJsonAsync(Url(job, "/state"), new { targetState = "cancelled" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PostAsJsonAsync(Url(job, "/waste"), new { inventoryItemId = rose, quantity = 1, reason = "outro", idempotencyKey = "chave-valida-1" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var foreign = await other.GetJsonAsync("/api/v1/assembly-jobs"))
        {
            foreign.Data().GetProperty("assemblyJobs").GetArrayLength().ShouldBe(0);
        }

        (await StateOfAsync(store, job)).ShouldBe("planned");
        (await RemainingAsync(store, rose)).ShouldBe(10);
    }

    [Fact]
    public async Task Reading_needs_an_admin_and_operating_needs_the_production_capability()
    {
        var store = await StoreKit.CreateAsync(factory);
        var rose = await store.MaterialAsync(stock: 10);
        var job = await store.JobAsync(1, null, (rose, 1, 0, true));

        (await store.Shopper.GetAsync("/api/v1/assembly-jobs")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await store.Shopper.PostAsync(Url(job, "/allocate"), null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email = $"c{Guid.NewGuid():N}@example.com", password = TestApi.StrongPassword });
        using var customerBody = await register.ReadJsonAsync();
        var customer = factory.ForStore(store.Slug, customerBody.Data().GetProperty("accessToken").GetString()!);
        (await customer.GetAsync("/api/v1/assembly-jobs")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await customer.PostAsync(Url(job, "/allocate"), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        async Task<HttpClient> StaffAsync(string role)
        {
            var email = $"u{Guid.NewGuid():N}@loja.com.br";
            var created = await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Equipe", email, password = TestApi.StrongPassword, role });
            using var body = await created.ReadJsonAsync();
            created.StatusCode.ShouldBe(HttpStatusCode.Created);
            return factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, email));
        }

        var cashier = await StaffAsync("caixa");
        (await cashier.GetAsync("/api/v1/assembly-jobs")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await cashier.PostAsync(Url(job, "/allocate"), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var email = $"g{Guid.NewGuid():N}@loja.com.br";
        using var managerBody = await (await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email, password = TestApi.StrongPassword, role = "gerente" })).ReadJsonAsync();
        var managerId = managerBody.Data().GetProperty("id").GetString()!;
        var manager = factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, email));
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "production.manage", effect = "deny" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await manager.GetAsync("/api/v1/assembly-jobs")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync(Url(job))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PostAsync(Url(job, "/allocate"), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PostAsync(Url(job, "/consume"), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PostAsJsonAsync(Url(job, "/waste"), new { inventoryItemId = rose, quantity = 1, reason = "outro", idempotencyKey = "chave-valida-1" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PatchAsJsonAsync(Url(job, "/state"), new { targetState = "cancelled" })).StatusCode.ShouldBe(HttpStatusCode.OK); // sem capability no Nest também
    }
}
