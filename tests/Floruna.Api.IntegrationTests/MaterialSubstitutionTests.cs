using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Production;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary><c>POST /substitutions</c>: a bancada propõe trocar um MATERIAL de um item do pedido (variação de custo, com consentimento).</summary>
[Collection(ApiCollection.Name)]
public sealed class MaterialSubstitutionTests(FlorunaApiFactory factory)
{
    private static async Task<string> OrderAsync(StoreKit store, string mode, bool confirm = true)
    {
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Ana Cliente",
            customerPhone = "(11) 99999-0000",
            customerEmail = "ana@cliente.com.br",
            items = new[] { new { productId = await store.ProductAsync(price: 10_000), quantity = 1 } },
            deliveryMethod = "retirada",
            substitutionMode = mode,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var id = body.Data().GetProperty("order").GetProperty("id").GetString()!;
        if (confirm)
        {
            (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{id}/status", new { status = "confirmado" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        return id;
    }

    private static object Body(string order, Guid original, Guid substitute, long costDelta = 500, string? key = null, object? job = null) => new
    {
        orderId = order,
        orderItemIndex = 0,
        jobId = job,
        originalInventoryItemId = original,
        substituteInventoryItemId = substitute,
        quantity = 12.5,
        costDelta,
        reason = "Rosa vermelha em falta",
        idempotencyKey = key ?? $"key-{Guid.NewGuid():N}",
    };

    [Fact]
    public async Task Ask_me_proposes_with_a_link_token_once_and_replays_without_it()
    {
        var store = await StoreKit.CreateAsync(factory);
        var order = await OrderAsync(store, "ask_me");
        var (red, pink) = (await store.MaterialAsync(), await store.MaterialAsync());
        var body = Body(order, red, pink, key: "troca-0000001");

        var created = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", body);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        string id, token;
        using (var json = await created.ReadJsonAsync())
        {
            var proposal = json.Data().GetProperty("substitutionProposal");
            id = proposal.GetProperty("id").GetString()!;
            proposal.GetProperty("state").GetString().ShouldBe("proposed");
            proposal.GetProperty("orderMode").GetString().ShouldBe("ask_me");
            proposal.GetProperty("originalInventoryItemId").GetString().ShouldBe(red.ToString());
            proposal.GetProperty("substituteInventoryItemId").GetString().ShouldBe(pink.ToString());
            proposal.GetProperty("quantity").GetDecimal().ShouldBe(12.5m);
            proposal.GetProperty("costDelta").GetInt64().ShouldBe(500);
            proposal.GetProperty("costDeltaPercent").GetDecimal().ShouldBe(5m); // 500 / 10000
            proposal.GetProperty("orderItemIndex").GetInt32().ShouldBe(0);
            proposal.TryGetProperty("consentTokenHash", out _).ShouldBeFalse();
            token = json.Data().GetProperty("consentToken").GetString()!;
            token.Length.ShouldBeGreaterThan(16);
        }

        var replay = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", body);
        replay.StatusCode.ShouldBe(HttpStatusCode.Created);
        using (var json = await replay.ReadJsonAsync())
        {
            json.Data().GetProperty("substitutionProposal").GetProperty("id").GetString().ShouldBe(id);
            json.Data().GetProperty("consentToken").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // O link do cliente aprova e a troca se aplica sozinha: só registra no pedido (o material é movido pela bancada).
        (await store.Shopper.PostAsJsonAsync($"/api/v1/substitutions/{id}/consent", new { token, approve = true })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var order2 = await store.GetJsonAsync($"/api/v1/orders/{order}");
        var applied = order2.Data().GetProperty("order").GetProperty("substitutions").EnumerateArray().ShouldHaveSingleItem();
        applied.GetProperty("originalProductId").GetString().ShouldBe(red.ToString());
        applied.GetProperty("quantity").GetDecimal().ShouldBe(12.5m);
    }

    [Fact]
    public async Task Preapproved_within_the_cost_tolerance_is_born_approved_and_above_it_asks()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (red, pink) = (await store.MaterialAsync(), await store.MaterialAsync());

        var small = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(await OrderAsync(store, "preapproved"), red, pink, costDelta: 500)); // +5% (política: 10%)
        using (var json = await small.ReadJsonAsync())
        {
            small.StatusCode.ShouldBe(HttpStatusCode.Created);
            // Propor nunca aplica: a aprovada espera o POST /apply.
            var id = json.Data().GetProperty("substitutionProposal").GetProperty("id").GetString();
            (await store.Admin.PostAsync($"/api/v1/substitutions/{id}/apply", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await store.Admin.PostAsync($"/api/v1/substitutions/{id}/apply", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
            json.Data().GetProperty("substitutionProposal").GetProperty("state").GetString().ShouldBe("approved");
            json.Data().GetProperty("substitutionProposal").GetProperty("decidedBy").GetString().ShouldBe("system");
            json.Data().GetProperty("consentToken").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        var big = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(await OrderAsync(store, "preapproved"), red, pink, costDelta: 2_000)); // +20%
        using var bigJson = await big.ReadJsonAsync();
        bigJson.Data().GetProperty("substitutionProposal").GetProperty("state").GetString().ShouldBe("proposed");
        bigJson.Data().GetProperty("consentToken").GetString().ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Exact_orders_refuse_and_the_references_must_exist_in_the_same_store()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var (red, pink) = (await store.MaterialAsync(), await store.MaterialAsync());
        var foreign = await other.MaterialAsync();

        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(await OrderAsync(store, "exact"), red, pink))).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var order = await OrderAsync(store, "ask_me");
        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, foreign))).StatusCode.ShouldBe(HttpStatusCode.NotFound); // item de outra loja
        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(Guid.NewGuid().ToString(), red, pink))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, pink, job: Guid.NewGuid()))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, red))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await other.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(order, foreign, foreign))).StatusCode.ShouldBe(HttpStatusCode.NotFound); // pedido de outra loja

        var badIndex = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", new { orderId = order, orderItemIndex = 5, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "falta", idempotencyKey = "chave-0000001" });
        badIndex.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_job_of_the_order_is_linked_and_one_of_another_order_is_refused()
    {
        var store = await StoreKit.CreateAsync(factory);
        var order = await OrderAsync(store, "ask_me");
        var other = await OrderAsync(store, "ask_me");
        var (red, pink) = (await store.MaterialAsync(), await store.MaterialAsync());
        Guid job = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            var planned = AssemblyJob.Plan(tenant, Guid.Parse(order), 0, null, "Buquê", 1, Guid.NewGuid(), 1,
                [new AssemblyJobLine(red.ToString(), 2, "stem", 0, true, null)], null, DateTimeOffset.UtcNow).Value;
            db.AssemblyJobs.Add(planned);
            await db.SaveChangesAsync();
            job = planned.Id;
        });

        var linked = await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, pink, job: job));
        linked.StatusCode.ShouldBe(HttpStatusCode.Created, await linked.Content.ReadAsStringAsync());
        using (var json = await linked.ReadJsonAsync())
        {
            json.Data().GetProperty("substitutionProposal").GetProperty("jobId").GetString().ShouldBe(job.ToString());
        }

        (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", Body(other, red, pink, job: job))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Validation_and_permissions()
    {
        var store = await StoreKit.CreateAsync(factory);
        var order = await OrderAsync(store, "ask_me");
        var (red, pink) = (await store.MaterialAsync(), await store.MaterialAsync());

        (await store.Shopper.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, pink))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email = $"c{Guid.NewGuid():N}@example.com", password = TestApi.StrongPassword });
        using (var customerBody = await register.ReadJsonAsync())
        {
            var customer = factory.ForStore(store.Slug, customerBody.Data().GetProperty("accessToken").GetString()!);
            (await customer.PostAsJsonAsync("/api/v1/substitutions", Body(order, red, pink))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        var cases = new object[]
        {
            new { orderId = "nao-e-id", orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "falta de rosa", idempotencyKey = "chave-0000001" },
            new { orderId = order, orderItemIndex = -1, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "falta de rosa", idempotencyKey = "chave-0000001" },
            new { orderId = order, orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 0, costDelta = 0, reason = "falta de rosa", idempotencyKey = "chave-0000001" },
            new { orderId = order, orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 2_000_000, reason = "falta de rosa", idempotencyKey = "chave-0000001" },
            new { orderId = order, orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "ab", idempotencyKey = "chave-0000001" },
            new { orderId = order, orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "falta de rosa", idempotencyKey = "curta" },
            new { orderId = order, orderItemIndex = 0, originalInventoryItemId = red, substituteInventoryItemId = pink, quantity = 1, costDelta = 0, reason = "falta de rosa", idempotencyKey = "chave com espaço" },
        };
        foreach (var bad in cases)
        {
            (await store.Admin.PostAsJsonAsync("/api/v1/substitutions", bad)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, JsonSerializer.Serialize(bad));
        }
    }
}
