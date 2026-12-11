using System.Net;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Operations;
using Floruna.Domain.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Floruna.Api.IntegrationTests;

/// <summary>Operações da plataforma (somente superadmin): métricas RED do processo e avisos/erros persistidos.</summary>
[Collection(ApiCollection.Name)]
public sealed class OperationsTests(FlorunaApiFactory factory)
{
    private async Task SeedLogsAsync(params AppLog[] logs)
    {
        var sink = factory.Services.GetRequiredService<IAppLogSink>();
        foreach (var log in logs)
        {
            sink.Capture(log);
        }

        await sink.FlushAsync(CancellationToken.None);
    }

    private static AppLog Log(string level, string context, string message, string tenant, string requestId = "") =>
        AppLog.Record(level, context, message, "stack", tenant, requestId, DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_metrics_snapshot_counts_requests_by_matched_route()
    {
        var admin = await factory.NewSuperAdminAsync();
        (await admin.GetAsync("/api/v1/products?page=1")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetAsync("/api/v1/inexistente")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var body = await (await admin.GetAsync("/api/v1/operations/metrics")).ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("scope").GetString().ShouldBe("process");
        data.GetProperty("note").GetString()!.ShouldContain("reiniciam");
        data.GetProperty("startedAt").ValueKind.ShouldBe(JsonValueKind.String);
        data.GetProperty("uptimeSeconds").GetInt64().ShouldBeGreaterThanOrEqualTo(0);
        var requests = data.GetProperty("requests");
        requests.GetProperty("total").GetInt64().ShouldBeGreaterThanOrEqualTo(3);
        requests.GetProperty("clientErrors").GetInt64().ShouldBeGreaterThanOrEqualTo(1);
        foreach (var key in new[] { "authentication", "checkout", "paymentWebhook", "paymentInitialization", "paymentLedger", "stockBalance" })
        {
            data.GetProperty("criticalFlows").TryGetProperty(key, out _).ShouldBeTrue(key);
        }

        data.GetProperty("memoryBytes").GetProperty("rss").GetInt64().ShouldBeGreaterThan(0);
        var routes = data.GetProperty("routes").EnumerateArray().ToList();
        var products = routes.First(r => r.GetProperty("method").GetString() == "GET" && r.GetProperty("route").GetString()!.StartsWith("/api/v1/products", StringComparison.Ordinal));
        products.GetProperty("count").GetInt64().ShouldBeGreaterThanOrEqualTo(1);
        products.GetProperty("averageDurationMs").GetDouble().ShouldBeGreaterThanOrEqualTo(0);
        routes.Select(r => r.GetProperty("count").GetInt64()).ShouldBe(routes.Select(r => r.GetProperty("count").GetInt64()).OrderDescending());
    }

    [Fact]
    public async Task Logs_are_listed_newest_first_with_filters_pagination_and_known_contexts()
    {
        var admin = await factory.NewSuperAdminAsync();
        var tag = $"t{Guid.NewGuid():N}"[..12];
        await SeedLogsAsync(
            Log("warn", $"Ctx.A.{tag}", $"estoque baixo {tag}", tag),
            Log("error", $"Ctx.B.{tag}", $"falha no pagamento {tag}", tag, requestId: $"req-{tag}"),
            Log("fatal", $"Ctx.A.{tag}", $"queda geral {tag}", "outra-loja"));

        using (var byTenant = await (await admin.GetAsync($"/api/v1/operations/logs?tenant={tag.ToUpperInvariant()}")).ReadJsonAsync())
        {
            var data = byTenant.Data();
            data.GetProperty("total").GetInt32().ShouldBe(2);
            data.GetProperty("pages").GetInt32().ShouldBe(1);
            var items = data.GetProperty("items").EnumerateArray().ToList();
            items.Select(i => i.GetProperty("level").GetString()).ShouldBe(["error", "warn"]);
            items[0].GetProperty("requestId").GetString().ShouldBe($"req-{tag}");
            items[0].GetProperty("stack").GetString().ShouldBe("stack");
            items[0].GetProperty("id").GetString().ShouldNotBeNullOrEmpty();
            items[0].GetProperty("createdAt").ValueKind.ShouldBe(JsonValueKind.String);
            data.GetProperty("contexts").EnumerateArray().Select(c => c.GetString()).ShouldContain($"Ctx.A.{tag}");
        }

        async Task<int> TotalAsync(string query)
        {
            using var body = await (await admin.GetAsync($"/api/v1/operations/logs?tenant={tag}&{query}")).ReadJsonAsync();
            return body.Data().GetProperty("total").GetInt32();
        }

        (await TotalAsync("level=error")).ShouldBe(1);
        (await TotalAsync("level=invalido")).ShouldBe(2); // nível desconhecido é ignorado, como no Nest
        (await TotalAsync($"context=Ctx.A.{tag}")).ShouldBe(1);
        (await TotalAsync("q=PAGAMENTO")).ShouldBe(1);
        (await TotalAsync($"q=req-{tag}")).ShouldBe(1);
        (await TotalAsync("q=%25")).ShouldBe(0); // curinga do LIKE não vaza

        using var paged = await (await admin.GetAsync($"/api/v1/operations/logs?tenant={tag}&limit=1&page=2")).ReadJsonAsync();
        paged.Data().GetProperty("items").GetArrayLength().ShouldBe(1);
        paged.Data().GetProperty("pages").GetInt32().ShouldBe(2);
        paged.Data().GetProperty("items")[0].GetProperty("level").GetString().ShouldBe("warn");
    }

    [Fact]
    public async Task Warnings_logged_by_the_application_are_persisted_but_information_is_not()
    {
        var admin = await factory.NewSuperAdminAsync();
        var tag = $"w{Guid.NewGuid():N}"[..12];
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger($"Teste.Operations.{tag}");
        logger.LogInformation("so informacao {Tag}", tag);
        logger.LogWarning(new InvalidOperationException("boom"), "aviso {Tag}", tag);
        await factory.Services.GetRequiredService<IAppLogSink>().FlushAsync(CancellationToken.None);

        using var body = await (await admin.GetAsync($"/api/v1/operations/logs?q={tag}")).ReadJsonAsync();
        var item = body.Data().GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("level").GetString().ShouldBe("warn");
        item.GetProperty("message").GetString()!.ShouldContain($"aviso {tag}");
        item.GetProperty("stack").GetString()!.ShouldContain("boom");
        item.GetProperty("context").GetString().ShouldBe($"Teste.Operations.{tag}");
    }

    [Fact]
    public async Task Only_the_superadmin_reaches_operations()
    {
        var store = await StoreKit.CreateAsync(factory);

        foreach (var path in new[] { "/api/v1/operations/metrics", "/api/v1/operations/logs" })
        {
            (await store.Shopper.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await store.Admin.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden); // dono da loja não é da plataforma
        }
    }
}
