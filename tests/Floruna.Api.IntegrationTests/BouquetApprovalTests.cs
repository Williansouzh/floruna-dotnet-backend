using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Aprovação do buquê pronto: a loja manda a foto, o comprador responde pelo token, e o despacho espera (ou a loja libera).</summary>
[Collection(ApiCollection.Name)]
public sealed class BouquetApprovalTests(FlorunaApiFactory factory)
{
    private static string Url(string order, string suffix = "") => $"/api/v1/orders/{order}/bouquet-previews{suffix}";

    private static async Task EnableAsync(StoreKit store, string onTimeout = "ship", int window = 10) =>
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { bouquetApprovalEnabled = true, bouquetApprovalOnTimeout = onTimeout, bouquetApprovalWindowMinutes = window }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

    private static async Task<(string Id, string Token)> ConfirmedOrderAsync(StoreKit store)
    {
        var (id, token) = await store.PlaceAsync(await store.ProductAsync());
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{id}/status", new { status = "confirmado" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (id, token);
    }

    private static Task<HttpResponseMessage> DispatchAsync(StoreKit store, string order) =>
        store.Admin.PatchAsJsonAsync($"/api/v1/orders/{order}/status", new { status = "em_entrega" });

    private static async Task<string> ErrorOf(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    /// <summary>Vence a rodada de aprovação (a primeira) dos pedidos, empurrando o prazo para o passado.</summary>
    private async Task ExpireAsync(params string[] orders)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database.ExecuteSqlRawAsync(
            "UPDATE orders SET bouquet_previews = jsonb_set(bouquet_previews, '{{0,ExpiresAt}}', " +
            "to_jsonb(to_char(now() at time zone 'utc' - interval '1 minute', 'YYYY-MM-DD\"T\"HH24:MI:SS.US') || '+00:00')) WHERE id = ANY({0})",
            orders.Select(Guid.Parse).ToArray());
    }

    [Fact]
    public async Task The_store_sends_the_photo_and_the_customer_approves_with_the_tracking_token()
    {
        var store = await StoreKit.CreateAsync(factory);
        await EnableAsync(store);
        var (order, token) = await ConfirmedOrderAsync(store);

        (await ErrorOf(await DispatchAsync(store, order), HttpStatusCode.Conflict)).ShouldContain("Envie a foto do buquê");

        var sent = await store.Admin.PostAsJsonAsync(Url(order), new { photoUrl = "/uploads/loja/buque.webp", note = "Trocamos a fita." });
        sent.StatusCode.ShouldBe(HttpStatusCode.Created, await sent.Content.ReadAsStringAsync());
        using (var body = await sent.ReadJsonAsync())
        {
            var preview = body.Data().GetProperty("order").GetProperty("bouquetPreviews").EnumerateArray().ShouldHaveSingleItem();
            preview.GetProperty("state").GetString().ShouldBe("awaiting");
            preview.GetProperty("photoUrl").GetString().ShouldBe("/uploads/loja/buque.webp");
            preview.GetProperty("storeNote").GetString().ShouldBe("Trocamos a fita.");
            preview.GetProperty("onTimeout").GetString().ShouldBe("ship");
        }

        (await ErrorOf(await DispatchAsync(store, order), HttpStatusCode.Conflict)).ShouldContain("Aguardando o cliente");

        // Token errado ou de outro pedido: "não existe" (não revela o que existe).
        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token = "token-que-nao-e-o-do-pedido", approve = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var approved = await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = true });
        approved.StatusCode.ShouldBe(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        using (var body = await approved.ReadJsonAsync())
        {
            var preview = body.Data().GetProperty("order").GetProperty("bouquetPreviews")[0];
            preview.GetProperty("state").GetString().ShouldBe("approved");
            preview.GetProperty("decidedBy").GetString().ShouldBe("customer");
            body.Data().GetProperty("order").TryGetProperty("accessToken", out _).ShouldBeFalse();
        }

        (await ErrorOf(await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = false, comment = "mudei de ideia" }), HttpStatusCode.Conflict))
            .ShouldContain("já foi respondida");
        (await DispatchAsync(store, order)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Asking_for_changes_needs_a_comment_blocks_dispatch_and_a_new_photo_replaces_the_round()
    {
        var store = await StoreKit.CreateAsync(factory);
        await EnableAsync(store);
        var (order, token) = await ConfirmedOrderAsync(store);
        (await store.Admin.PostAsJsonAsync(Url(order), new { photoUrl = "https://cdn.test/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = false })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = false, comment = "Quero mais verde" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ErrorOf(await DispatchAsync(store, order), HttpStatusCode.Conflict)).ShouldContain("pediu ajustes");

        var second = await store.Admin.PostAsJsonAsync(Url(order), new { photoUrl = "https://cdn.test/b.webp" });
        using var body = await second.ReadJsonAsync();
        var previews = body.Data().GetProperty("order").GetProperty("bouquetPreviews").EnumerateArray().ToList();
        previews.Count.ShouldBe(2);
        previews[0].GetProperty("state").GetString().ShouldBe("changes_requested");
        previews[0].GetProperty("customerComment").GetString().ShouldBe("Quero mais verde");
        previews[1].GetProperty("state").GetString().ShouldBe("awaiting");
    }

    [Fact]
    public async Task The_store_can_release_dispatch_with_or_without_a_photo_and_only_once()
    {
        var store = await StoreKit.CreateAsync(factory);
        await EnableAsync(store);
        var (order, _) = await ConfirmedOrderAsync(store);

        var released = await store.Admin.PostAsync(Url(order, "/release"), null);
        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        using (var body = await released.ReadJsonAsync())
        {
            var preview = body.Data().GetProperty("order").GetProperty("bouquetPreviews").EnumerateArray().ShouldHaveSingleItem();
            preview.GetProperty("state").GetString().ShouldBe("released");
            preview.GetProperty("photoUrl").GetString().ShouldBeEmpty();
            preview.GetProperty("decidedBy").GetString().ShouldBe(store.Email);
        }

        (await ErrorOf(await store.Admin.PostAsync(Url(order, "/release"), null), HttpStatusCode.Conflict)).ShouldContain("já está liberado");
        (await DispatchAsync(store, order)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Com foto esperando: libera a rodada existente.
        var (second, _) = await ConfirmedOrderAsync(store);
        (await store.Admin.PostAsJsonAsync(Url(second), new { photoUrl = "/uploads/x.webp" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await store.Admin.PostAsync(Url(second, "/release"), null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DispatchAsync(store, second)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Silence_follows_the_store_rule_and_the_sweep_records_the_expiry()
    {
        var store = await StoreKit.CreateAsync(factory);
        await EnableAsync(store, onTimeout: "hold");
        var (held, _) = await ConfirmedOrderAsync(store);
        (await store.Admin.PostAsJsonAsync(Url(held), new { photoUrl = "/uploads/h.webp" })).StatusCode.ShouldBe(HttpStatusCode.Created);

        await EnableAsync(store, onTimeout: "ship");
        var (shipped, _) = await ConfirmedOrderAsync(store);
        (await store.Admin.PostAsJsonAsync(Url(shipped), new { photoUrl = "/uploads/s.webp" })).StatusCode.ShouldBe(HttpStatusCode.Created);

        await ExpireAsync(held, shipped);

        // Antes de a varredura gravar: a regra já trata como vencida.
        (await ErrorOf(await DispatchAsync(store, held), HttpStatusCode.Conflict)).ShouldContain("libere o envio manualmente");
        (await DispatchAsync(store, shipped)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var processed = await factory.Services.GetRequiredService<global::Floruna.Infrastructure.Ordering.BouquetExpiryJob>().RunOnceAsync(CancellationToken.None);
        processed.ShouldBeGreaterThanOrEqualTo(2);
        foreach (var order in new[] { held, shipped })
        {
            using var body = await store.GetJsonAsync($"/api/v1/orders/{order}");
            var preview = body.Data().GetProperty("order").GetProperty("bouquetPreviews")[0];
            preview.GetProperty("state").GetString().ShouldBe("expired");
            preview.GetProperty("decidedBy").GetString().ShouldBe("system");
        }

        // O modo "segurar" só sai com a liberação da loja.
        (await store.Admin.PostAsync(Url(held, "/release"), null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DispatchAsync(store, held)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_late_answer_gets_a_conflict_and_the_expiry_is_recorded()
    {
        var store = await StoreKit.CreateAsync(factory);
        await EnableAsync(store);
        var (order, token) = await ConfirmedOrderAsync(store);
        (await store.Admin.PostAsJsonAsync(Url(order), new { photoUrl = "/uploads/h.webp" })).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ExpireAsync(order);

        (await ErrorOf(await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = true }), HttpStatusCode.Conflict)).ShouldContain("prazo");

        using var body = await store.GetJsonAsync($"/api/v1/orders/{order}");
        body.Data().GetProperty("order").GetProperty("bouquetPreviews")[0].GetProperty("state").GetString().ShouldBe("expired");
    }

    [Fact]
    public async Task Dispatch_is_not_gated_when_the_feature_is_off_and_cancel_is_never_blocked()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (off, _) = await ConfirmedOrderAsync(store);
        (await DispatchAsync(store, off)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await EnableAsync(store);
        var (on, _) = await ConfirmedOrderAsync(store);
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{on}/status", new { status = "cancelado" })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Only_confirmed_or_in_preparation_orders_and_valid_photo_urls_are_accepted()
    {
        var store = await StoreKit.CreateAsync(factory);
        var (pending, _) = await store.PlaceAsync(await store.ProductAsync());

        (await ErrorOf(await store.Admin.PostAsJsonAsync(Url(pending), new { photoUrl = "/uploads/a.webp" }), HttpStatusCode.Conflict)).ShouldContain("confirmado ou em preparo");
        var (order, _) = await ConfirmedOrderAsync(store);
        foreach (var bad in new object[] { new { }, new { photoUrl = "//evil.com/a.webp" }, new { photoUrl = "javascript:alert(1)" }, new { photoUrl = "/uploads/a.webp", note = new string('x', 501) } })
        {
            (await store.Admin.PostAsJsonAsync(Url(order), bad)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await store.Admin.PostAsJsonAsync(Url(Guid.NewGuid().ToString()), new { photoUrl = "/uploads/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Permissions_and_stores_are_isolated()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        var (order, token) = await ConfirmedOrderAsync(store);

        // Sem login: não envia nem libera.
        (await store.Shopper.PostAsJsonAsync(Url(order), new { photoUrl = "/uploads/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await store.Shopper.PostAsync(Url(order, "/release"), null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Cliente logado também não.
        var customer = await CustomerAsync(store);
        (await customer.PostAsJsonAsync(Url(order), new { photoUrl = "/uploads/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Outra loja não enxerga o pedido; nem o token resolve.
        (await other.Admin.PostAsJsonAsync(Url(order), new { photoUrl = "/uploads/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Admin.PostAsync(Url(order, "/release"), null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Corpo inválido na decisão.
        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token = "curto", approve = true })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Shopper.PostAsJsonAsync(Url(order, "/decision"), new { token, approve = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound); // ainda sem foto
    }

    private static async Task<HttpClient> CustomerAsync(StoreKit store)
    {
        var email = $"c{Guid.NewGuid():N}@cliente.com.br";
        var register = await store.Shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Cliente Teste", email, password = TestApi.StrongPassword });
        register.StatusCode.ShouldBe(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());
        using var body = await register.ReadJsonAsync();
        var client = store.Factory.ForStore(store.Slug, body.Data().GetProperty("accessToken").GetString()!);
        return client;
    }
}
