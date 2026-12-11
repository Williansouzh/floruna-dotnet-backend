using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Conferência de estoque: compara saldo x razão x lotes e registra as diferenças, sem corrigir nada.</summary>
[Collection(ApiCollection.Name)]
public sealed class StockReconciliationTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task A_clean_store_reconciles_without_differences()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 10);
        await store.ProductAsync(stock: 3);
        var (order, _) = await store.PlaceAsync(product, quantity: 2);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{order}/status", new { status = "confirmado" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var run = body.Data().GetProperty("stockReconciliationRun");
        run.GetProperty("state").GetString().ShouldBe("completed");
        run.GetProperty("trigger").GetString().ShouldBe("user");
        run.GetProperty("itemsChecked").GetInt32().ShouldBe(2);
        run.GetProperty("discrepanciesFound").GetInt32().ShouldBe(0);
        run.TryGetProperty("tenantId", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_corrupted_balance_is_reported_against_the_ledger_and_the_lots_but_not_fixed()
    {
        var store = await StoreKit.CreateAsync(factory);
        var product = await store.ProductAsync(stock: 5);
        await SqlAsync($"UPDATE stock_items SET on_hand = on_hand + 3 WHERE product_id = {Guid.Parse(product)}");

        using var created = await (await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null)).ReadJsonAsync();
        var runId = created.Data().GetProperty("stockReconciliationRun").GetProperty("id").GetString()!;
        created.Data().GetProperty("stockReconciliationRun").GetProperty("discrepanciesFound").GetInt32().ShouldBe(2);

        using var report = await store.GetJsonAsync($"/api/v1/stock/reconciliation-runs/{runId}");
        report.Data().GetProperty("stockReconciliationRun").GetProperty("id").GetString().ShouldBe(runId);
        var differences = report.Data().GetProperty("stockDiscrepancies").EnumerateArray().ToList();
        differences.Select(d => d.GetProperty("kind").GetString()).OrderBy(k => k).ShouldBe(["ledger", "lots"]);
        foreach (var difference in differences)
        {
            difference.GetProperty("productId").GetString().ShouldBe(product);
            difference.GetProperty("expected").GetInt32().ShouldBe(5);
            difference.GetProperty("actual").GetInt32().ShouldBe(8);
            difference.GetProperty("delta").GetInt32().ShouldBe(3);
        }

        // Conferir não corrige: o saldo continua o mesmo.
        (await OnHandAsync(Guid.Parse(product))).ShouldBe(8);

        await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null);
        using var list = await store.GetJsonAsync("/api/v1/stock/reconciliation-runs");
        var runs = list.Data().GetProperty("stockReconciliationRuns").EnumerateArray().ToList();
        runs.Count.ShouldBe(2);
        runs[1].GetProperty("id").GetString().ShouldBe(runId); // mais recente primeiro
    }

    [Fact]
    public async Task Runs_belong_to_the_store_and_requesting_needs_the_capability()
    {
        var store = await StoreKit.CreateAsync(factory);
        using var created = await (await store.Admin.PostAsync("/api/v1/stock/reconciliation-runs", null)).ReadJsonAsync();
        var runId = created.Data().GetProperty("stockReconciliationRun").GetProperty("id").GetString()!;

        var other = await StoreKit.CreateAsync(factory);
        (await other.Admin.GetAsync($"/api/v1/stock/reconciliation-runs/{runId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var foreign = await other.GetJsonAsync("/api/v1/stock/reconciliation-runs"))
        {
            foreign.Data().GetProperty("stockReconciliationRuns").GetArrayLength().ShouldBe(0);
        }

        var email = $"g{Guid.NewGuid():N}@loja.com.br";
        using var manager = await (await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email, password = TestApi.StrongPassword, role = "gerente" })).ReadJsonAsync();
        var managerId = manager.Data().GetProperty("id").GetString()!;
        (await store.Admin.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "inventory.reconcile", effect = "deny" }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var managerClient = factory.ForStore(store.Slug, await factory.LoginStaffAsync(store.Slug, email));

        (await managerClient.PostAsync("/api/v1/stock/reconciliation-runs", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await managerClient.GetAsync("/api/v1/stock/reconciliation-runs")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Shopper.GetAsync("/api/v1/stock/reconciliation-runs")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task SqlAsync(FormattableString sql)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database.ExecuteSqlAsync(sql);
    }

    private async Task<int> OnHandAsync(Guid productId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        return await db.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM stock_items WHERE product_id = {productId}").SingleAsync();
    }
}
