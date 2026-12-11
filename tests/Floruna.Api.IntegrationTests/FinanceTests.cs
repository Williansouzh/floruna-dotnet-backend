using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Financeiro do lojista: plano de contas, títulos e baixas, fornecedores e compras com entrada no estoque.</summary>
[Collection(ApiCollection.Name)]
public sealed class FinanceTests(FlorunaApiFactory factory)
{
    private static readonly string Tomorrow = DateTimeOffset.UtcNow.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Configuration_seeds_the_default_chart_of_accounts_once_even_under_concurrency()
    {
        var admin = await AdminAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => admin.GetAsync("/api/v1/finance/configuration")));
        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK);

        using var body = await (await admin.GetAsync("/api/v1/finance/configuration")).ReadJsonAsync();
        var categories = body.Data().GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("systemKey").GetString()).ToList();
        categories.Count.ShouldBe(5);
        categories.ShouldBe(["purchases", "expenses", "events", "subscriptions", "sales"], ignoreOrder: true);
        body.Data().GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("type").GetString()).ShouldBe(["bank", "cash", "gateway"]);
    }

    [Fact]
    public async Task Entry_is_settled_partially_reversed_once_and_then_canceled()
    {
        var admin = await AdminAsync();
        var account = await AccountAsync(admin, "cash");

        var created = await admin.PostAsJsonAsync("/api/v1/finance/entries", new { direction = "payable", description = "Aluguel", dueDate = Tomorrow, amount = 10_000 });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var entry = await created.ReadJsonAsync();
        var entryId = entry.Data().GetProperty("id").GetString();
        entry.Data().GetProperty("status").GetString().ShouldBe("scheduled");
        entry.Data().GetProperty("origin").GetProperty("type").GetString().ShouldBe("manual");
        entry.Data().GetProperty("createdBy").GetString().ShouldBe("Dona da Loja");

        var settle = await admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/settlements", new { amount = 4_000, occurredAt = Tomorrow, cashAccountId = account, paymentMethod = "pix" });
        settle.StatusCode.ShouldBe(HttpStatusCode.Created, await settle.Content.ReadAsStringAsync());
        using var settlement = await settle.ReadJsonAsync();
        var settlementId = settlement.Data().GetProperty("id").GetString();
        settlement.Data().GetProperty("type").GetString().ShouldBe("settlement");

        (await admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/settlements", new { amount = 7_000, occurredAt = Tomorrow, cashAccountId = account, paymentMethod = "pix" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await EntryAsync(admin, entryId!)).GetProperty("status").GetString().ShouldBe("partial");
        (await admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/cancel", new { reason = "erro" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Estorno repetido devolve o mesmo estorno: o saldo volta uma vez só.
        var reversals = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => admin.PostAsJsonAsync($"/api/v1/finance/settlements/{settlementId}/reverse", new { reason = "duplicada" })));
        reversals.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Created);
        var reversalIds = new HashSet<string>();
        foreach (var reversal in reversals)
        {
            using var doc = await reversal.ReadJsonAsync();
            doc.Data().GetProperty("type").GetString().ShouldBe("reversal");
            reversalIds.Add(doc.Data().GetProperty("id").GetString()!);
        }

        reversalIds.Count.ShouldBe(1);
        var reverted = await EntryAsync(admin, entryId!);
        reverted.GetProperty("openAmount").GetInt64().ShouldBe(10_000);
        reverted.GetProperty("settledAmount").GetInt64().ShouldBe(0);
        reverted.GetProperty("status").GetString().ShouldBe("scheduled");

        var cancel = await admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/cancel", new { reason = "lançado em dobro" });
        cancel.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var canceled = await cancel.ReadJsonAsync();
        canceled.Data().GetProperty("status").GetString().ShouldBe("canceled");
        canceled.Data().GetProperty("cancellationReason").GetString().ShouldBe("lançado em dobro");
    }

    [Fact]
    public async Task Concurrent_settlements_never_exceed_the_open_amount()
    {
        var admin = await AdminAsync();
        var account = await AccountAsync(admin, "bank");
        using var entry = await (await admin.PostAsJsonAsync("/api/v1/finance/entries", new { direction = "receivable", description = "Evento", dueDate = Tomorrow, amount = 10_000 })).ReadJsonAsync();
        var entryId = entry.Data().GetProperty("id").GetString();

        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/settlements", new { amount = 3_000, occurredAt = Tomorrow, cashAccountId = account, paymentMethod = "pix" })));

        attempts.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(3);
        attempts.Count(r => r.StatusCode == HttpStatusCode.BadRequest).ShouldBe(2);
        (await EntryAsync(admin, entryId!)).GetProperty("openAmount").GetInt64().ShouldBe(1_000);
    }

    [Fact]
    public async Task Dashboard_and_cash_flow_follow_the_nest_aggregation_shape()
    {
        var admin = await AdminAsync();
        var account = await AccountAsync(admin, "cash");
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await admin.PostAsJsonAsync("/api/v1/finance/entries", new { direction = "payable", description = "Fornecedor atrasado", dueDate = yesterday, amount = 2_500 });
        using var receivable = await (await admin.PostAsJsonAsync("/api/v1/finance/entries", new { direction = "receivable", description = "Casamento", dueDate = Tomorrow, amount = 8_000 })).ReadJsonAsync();
        await admin.PostAsJsonAsync($"/api/v1/finance/entries/{receivable.Data().GetProperty("id").GetString()}/settlements",
            new { amount = 3_000, occurredAt = DateTimeOffset.UtcNow, cashAccountId = account, paymentMethod = "pix" });

        using var overdue = await (await admin.GetAsync("/api/v1/finance/entries?status=overdue")).ReadJsonAsync();
        overdue.Data().GetArrayLength().ShouldBe(1);

        using var body = await (await admin.GetAsync("/api/v1/finance/dashboard")).ReadJsonAsync();
        var summary = body.Data().GetProperty("summary").EnumerateArray().ToList();
        Row(summary, "payable", "overdue").GetProperty("amount").GetInt64().ShouldBe(2_500);
        Row(summary, "receivable", "partial").GetProperty("amount").GetInt64().ShouldBe(5_000);
        Row(summary, "receivable", "partial").GetProperty("count").GetInt64().ShouldBe(1);
        var realized = body.Data().GetProperty("realizedThisMonth").EnumerateArray().Single();
        realized.GetProperty("_id").GetString().ShouldBe("receivable");
        realized.GetProperty("amount").GetInt64().ShouldBe(3_000);
        body.Data().GetProperty("projected30Days").GetArrayLength().ShouldBe(2);
        body.Data().GetProperty("accounts").GetArrayLength().ShouldBe(3);

        using var flow = await (await admin.GetAsync($"/api/v1/finance/cash-flow?from={yesterday}&to={Tomorrow}")).ReadJsonAsync();
        var days = flow.Data().EnumerateArray().ToList();
        days.Count.ShouldBe(2);
        days[0].GetProperty("_id").GetProperty("date").GetString().ShouldBe(yesterday);
        days[1].GetProperty("_id").GetProperty("direction").GetString().ShouldBe("receivable");
        days[1].GetProperty("amount").GetInt64().ShouldBe(5_000);
        (await admin.GetAsync("/api/v1/finance/cash-flow?from=ontem")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Suppliers_are_unique_by_document_and_archived_ones_cannot_receive_purchases()
    {
        var admin = await AdminAsync();
        var created = await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "Flores do Campo", document = "12.345.678/0001-90", email = "VENDAS@Campo.com.br" });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var supplier = await created.ReadJsonAsync();
        supplier.Data().GetProperty("document").GetString().ShouldBe("12345678000190");
        supplier.Data().GetProperty("email").GetString().ShouldBe("vendas@campo.com.br");
        var supplierId = supplier.Data().GetProperty("id").GetString();

        (await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "Outro", document = "12345678000190" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "Sem documento" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await admin.PostAsync($"/api/v1/finance/suppliers/{supplierId}/archive", null)).StatusCode.ShouldBe(HttpStatusCode.Created);
        using var list = await (await admin.GetAsync("/api/v1/finance/suppliers")).ReadJsonAsync();
        list.Data().EnumerateArray().Select(s => s.GetProperty("active").GetBoolean()).ShouldBe([true, false]);

        var productId = await ProductAsync(admin, stock: 0);
        var purchase = await admin.PostAsJsonAsync("/api/v1/finance/purchases", PurchaseBody(supplierId!, productId, 1, 1_000, [1_000]));
        purchase.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Purchase_goes_from_draft_to_payables_and_stock_entries_idempotently()
    {
        var admin = await AdminAsync();
        using var supplier = await (await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "Atacado Holambra" })).ReadJsonAsync();
        var supplierId = supplier.Data().GetProperty("id").GetString()!;
        var productId = await ProductAsync(admin, stock: 0);

        (await admin.PostAsJsonAsync("/api/v1/finance/purchases", PurchaseBody(supplierId, productId, 10, 500, [3_000, 2_000])))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest); // 10 × 500 + 1.000 de frete = 6.000 ≠ 5.000

        var created = await admin.PostAsJsonAsync("/api/v1/finance/purchases", PurchaseBody(supplierId, productId, 10, 500, [3_000, 3_000]));
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var draft = await created.ReadJsonAsync();
        var purchaseId = draft.Data().GetProperty("id").GetString();
        draft.Data().GetProperty("status").GetString().ShouldBe("draft");
        draft.Data().GetProperty("total").GetInt64().ShouldBe(6_000);
        draft.Data().GetProperty("number").GetString()!.ShouldStartWith("CP-");

        var ordered = await admin.PostAsync($"/api/v1/finance/purchases/{purchaseId}/order", null);
        ordered.StatusCode.ShouldBe(HttpStatusCode.Created, await ordered.Content.ReadAsStringAsync());
        using (var doc = await ordered.ReadJsonAsync())
        {
            doc.Data().GetProperty("status").GetString().ShouldBe("ordered");
            doc.Data().GetProperty("payableEntryIds").GetArrayLength().ShouldBe(2);
        }

        (await admin.PostAsync($"/api/v1/finance/purchases/{purchaseId}/order", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var payables = await (await admin.GetAsync("/api/v1/finance/entries?direction=payable")).ReadJsonAsync())
        {
            var entries = payables.Data().EnumerateArray().ToList();
            entries.Count.ShouldBe(2);
            entries.ShouldAllBe(e => e.GetProperty("origin").GetProperty("type").GetString() == "purchase" && e.GetProperty("counterpartName").GetString() == "Atacado Holambra");
        }

        // Duplo clique no "receber": a mesma chave não dá entrada duas vezes.
        var first = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            admin.PostAsJsonAsync($"/api/v1/finance/purchases/{purchaseId}/receive", new { items = new[] { new { productId, quantity = 4, unitCost = 550 } }, idempotencyKey = "conferencia-1" })));
        first.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Created);
        (await OnHandAsync(admin, productId)).ShouldBe(4);

        var rest = await admin.PostAsJsonAsync($"/api/v1/finance/purchases/{purchaseId}/receive", new { items = new[] { new { productId, quantity = 6 } }, idempotencyKey = "conferencia-2" });
        rest.StatusCode.ShouldBe(HttpStatusCode.Created, await rest.Content.ReadAsStringAsync());
        using (var doc = await rest.ReadJsonAsync())
        {
            doc.Data().GetProperty("status").GetString().ShouldBe("received");
            doc.Data().GetProperty("items")[0].GetProperty("receivedQuantity").GetInt32().ShouldBe(10);
        }

        (await OnHandAsync(admin, productId)).ShouldBe(10);
        (await admin.PostAsJsonAsync($"/api/v1/finance/purchases/{purchaseId}/receive", new { items = new[] { new { productId, quantity = 1 } }, idempotencyKey = "conferencia-3" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var receipts = await (await admin.GetAsync($"/api/v1/finance/purchases/{purchaseId}/receipts")).ReadJsonAsync();
        var lines = receipts.Data().EnumerateArray().Select(r => r.GetProperty("lines")[0]).ToList();
        lines.Select(l => l.GetProperty("quantity").GetInt32()).ShouldBe([4, 6]);
        lines[0].GetProperty("unitCost").GetInt64().ShouldBe(550);
        lines.ShouldAllBe(l => l.GetProperty("state").GetString() == "applied" && l.GetProperty("movementId").ValueKind == JsonValueKind.String);
        using var bad = await (await admin.GetAsync("/api/v1/finance/purchases/nao-e-um-id/receipts")).ReadJsonAsync();
        bad.Data().GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Suggestions_list_products_at_or_below_the_alert_threshold()
    {
        var admin = await AdminAsync();
        var low = await ProductAsync(admin, stock: 1);
        await ProductAsync(admin, stock: 50);

        using var body = await (await admin.GetAsync("/api/v1/finance/purchases/suggestions")).ReadJsonAsync();
        var suggestion = body.Data().EnumerateArray().Single();
        suggestion.GetProperty("productId").GetString().ShouldBe(low);
        suggestion.GetProperty("stock").GetInt32().ShouldBe(1);
        var threshold = suggestion.GetProperty("lowStockThreshold").GetInt32();
        suggestion.GetProperty("suggestedQuantity").GetInt32().ShouldBe(Math.Max(threshold + 7 - 1, 1));
        suggestion.GetProperty("unitCost").GetInt64().ShouldBe(4_000);
    }

    [Fact]
    public async Task Stores_never_see_or_touch_each_others_finance_and_only_admins_get_in()
    {
        var admin = await AdminAsync();
        var account = await AccountAsync(admin, "cash");
        using var entry = await (await admin.PostAsJsonAsync("/api/v1/finance/entries", new { direction = "payable", description = "Luz", dueDate = Tomorrow, amount = 1_000 })).ReadJsonAsync();
        var entryId = entry.Data().GetProperty("id").GetString();
        using var supplier = await (await admin.PostAsJsonAsync("/api/v1/finance/suppliers", new { name = "Vizinho" })).ReadJsonAsync();
        var supplierId = supplier.Data().GetProperty("id").GetString();

        var (otherSlug, otherEmail) = await factory.SignupStoreAsync();
        var other = factory.ForStore(otherSlug, await factory.LoginStaffAsync(otherSlug, otherEmail));
        using (var list = await (await other.GetAsync("/api/v1/finance/entries")).ReadJsonAsync())
        {
            list.Data().GetArrayLength().ShouldBe(0);
        }

        using (var suppliers = await (await other.GetAsync("/api/v1/finance/suppliers")).ReadJsonAsync())
        {
            suppliers.Data().GetArrayLength().ShouldBe(0);
        }

        var otherAccount = await AccountAsync(other, "cash");
        (await other.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/settlements", new { amount = 1_000, occurredAt = Tomorrow, cashAccountId = otherAccount, paymentMethod = "pix" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/settlements", new { amount = 1_000, occurredAt = Tomorrow, cashAccountId = otherAccount, paymentMethod = "pix" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest); // conta de outra loja
        (await other.PostAsJsonAsync($"/api/v1/finance/entries/{entryId}/cancel", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.PostAsync($"/api/v1/finance/suppliers/{supplierId}/archive", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await EntryAsync(admin, entryId!)).GetProperty("status").GetString().ShouldBe("scheduled");
        account.ShouldNotBe(otherAccount);

        var anonymous = factory.ForStore(otherSlug);
        (await anonymous.GetAsync("/api/v1/finance/dashboard")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ── Apoio ────────────────────────────────────────────────────────────

    private static object PurchaseBody(string supplierId, string productId, int quantity, long unitCost, long[] installments) => new
    {
        supplierId,
        items = new[] { new { productId, quantity, unitCost } },
        freightAmount = 1_000,
        paymentPlan = installments.Select((amount, i) => new { dueDate = DateTimeOffset.UtcNow.AddDays(30 * (i + 1)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), amount }).ToArray(),
    };

    private static JsonElement Row(List<JsonElement> rows, string direction, string status) =>
        rows.Single(r => r.GetProperty("_id").GetProperty("direction").GetString() == direction && r.GetProperty("_id").GetProperty("status").GetString() == status);

    private async Task<HttpClient> AdminAsync()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        return factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
    }

    private static async Task<string> AccountAsync(HttpClient admin, string type)
    {
        using var body = await (await admin.GetAsync("/api/v1/finance/configuration")).ReadJsonAsync();
        return body.Data().GetProperty("accounts").EnumerateArray().Single(a => a.GetProperty("type").GetString() == type).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> EntryAsync(HttpClient admin, string id)
    {
        using var body = await (await admin.GetAsync("/api/v1/finance/entries")).ReadJsonAsync();
        return body.Data().EnumerateArray().Single(e => e.GetProperty("id").GetString() == id).Clone();
    }

    private static async Task<string> ProductAsync(HttpClient admin, int stock)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 10_000,
            cost = 4_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock,
            isActive = true,
            isFeatured = false,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("product").GetProperty("id").GetString()!;
    }

    private static async Task<int> OnHandAsync(HttpClient admin, string productId)
    {
        using var body = await (await admin.GetAsync("/api/v1/products/manage?limit=100")).ReadJsonAsync();
        return body.Data().GetProperty("products").EnumerateArray().Single(p => p.GetProperty("id").GetString() == productId)
            .GetProperty("availability").GetProperty("onHand").GetInt32();
    }
}
