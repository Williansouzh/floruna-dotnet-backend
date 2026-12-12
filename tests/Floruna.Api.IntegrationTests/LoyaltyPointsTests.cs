using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Infrastructure.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Fidelidade completa (paridade com o Nest): pontos, cashback por categoria, adesão exigida e pontos por avaliação.</summary>
[Collection(ApiCollection.Name)]
public sealed class LoyaltyPointsTests(FlorunaApiFactory factory)
{
    private const string Buyer = "bia@pontos.com.br";

    [Fact]
    public async Task Delivery_earns_points_and_category_cashback_shown_in_wallet_statement_and_liability()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new
        {
            enabled = true,
            requireOptIn = false,
            cashbackPercent = 10,
            cashbackMinRedemption = 100,
            pointsPerBrl = 2,
            pointCentsValue = 1,
            cashbackByCategory = new[] { new { categoryId = "buques", percent = 5 } },
        });
        var customer = await CustomerAsync(slug);
        var product = await ProductAsync(admin, "buques");

        var order = await CheckoutAsync(customer, product);
        await DeliverAsync(admin, order.Id);
        await DrainAsync();
        await DrainAsync(); // replay não credita de novo

        using (var wallet = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync())
        {
            var account = wallet.Data().GetProperty("account");
            account.GetProperty("cashbackBalance").GetInt64().ShouldBe(500); // 5% (categoria), não os 10% padrão
            account.GetProperty("pointsBalance").GetInt64().ShouldBe(200); // R$ 100,00 x 2
            wallet.Data().GetProperty("participating").GetBoolean().ShouldBeTrue();
            wallet.Data().GetProperty("expiring").GetProperty("points").GetProperty("amount").GetInt64().ShouldBe(200);
            wallet.Data().GetProperty("redeemable").GetProperty("pointCentsValue").GetInt32().ShouldBe(1);
        }

        using (var statement = await (await customer.GetAsync("/api/v1/loyalty/me/statement")).ReadJsonAsync())
        {
            var entries = statement.Data().GetProperty("entries").EnumerateArray().ToList();
            entries.ShouldContain(e => e.GetProperty("kind").GetString() == "points" && e.GetProperty("reason").GetString() == "order_earned" && e.GetProperty("amount").GetInt64() == 200);
            entries.ShouldContain(e => e.GetProperty("kind").GetString() == "cashback" && e.GetProperty("amount").GetInt64() == 500);
        }

        using (var liability = await (await admin.GetAsync("/api/v1/loyalty/liability")).ReadJsonAsync())
        {
            liability.Data().GetProperty("cashbackCents").GetInt64().ShouldBe(500);
            liability.Data().GetProperty("points").GetInt64().ShouldBe(200);
            liability.Data().GetProperty("pointsCents").GetInt64().ShouldBe(200);
            liability.Data().GetProperty("totalCents").GetInt64().ShouldBe(700);
        }

        // Ajuste manual de pontos: débito maior que o saldo é recusado; o resto entra no razão.
        var accountId = await AccountIdAsync(customer);
        (await admin.PostAsJsonAsync($"/api/v1/loyalty/accounts/{accountId}/adjust", new { kind = "points", amount = -500, reason = "Correção de teste" }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var debit = await admin.PostAsJsonAsync($"/api/v1/loyalty/accounts/{accountId}/adjust", new { kind = "points", amount = -50, reason = "Correção de teste" });
        debit.StatusCode.ShouldBe(HttpStatusCode.OK, await debit.Content.ReadAsStringAsync());
        using var adjusted = await debit.ReadJsonAsync();
        adjusted.Data().GetProperty("account").GetProperty("pointsBalance").GetInt64().ShouldBe(150);
        adjusted.Data().GetProperty("account").GetProperty("cashbackBalance").GetInt64().ShouldBe(500);
    }

    [Fact]
    public async Task Without_opt_in_nothing_accrues_and_after_opt_in_the_next_delivery_does()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new { enabled = true, cashbackPercent = 10, cashbackMinRedemption = 100 }); // requireOptIn: padrão ligado
        using (var program = await (await admin.GetAsync("/api/v1/loyalty/program")).ReadJsonAsync())
        {
            program.Data().GetProperty("program").GetProperty("requireOptIn").GetBoolean().ShouldBeTrue();
        }

        var customer = await CustomerAsync(slug);
        var product = await ProductAsync(admin, "buques");

        var first = await CheckoutAsync(customer, product);
        await DeliverAsync(admin, first.Id);
        await DrainAsync();
        using (var wallet = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync())
        {
            wallet.Data().GetProperty("participating").GetBoolean().ShouldBeFalse();
            wallet.Data().GetProperty("account").GetProperty("cashbackBalance").GetInt64().ShouldBe(0);
            wallet.Data().GetProperty("account").GetProperty("ordersCount").GetInt32().ShouldBe(0); // a compra não entrou nos totais
        }

        (await customer.PostAsync("/api/v1/loyalty/me/opt-in", null)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var second = await CheckoutAsync(customer, product);
        await DeliverAsync(admin, second.Id);
        await DrainAsync();

        using var after = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync();
        after.Data().GetProperty("participating").GetBoolean().ShouldBeTrue();
        after.Data().GetProperty("account").GetProperty("cashbackBalance").GetInt64().ShouldBe(1_000);
        after.Data().GetProperty("account").GetProperty("pointsBalance").GetInt64().ShouldBe(100); // padrão: 1 ponto por real
        after.Data().GetProperty("account").GetProperty("ordersCount").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task Approved_review_earns_points_once_by_effort()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new
        {
            enabled = true,
            requireOptIn = false,
            reviewPoints = new { ratingOnly = 0, withText = 50, withLongText = 100, withPhoto = 150, withPhotoAndLongText = 200, longTextMinLength = 20 },
        });
        var customer = await CustomerAsync(slug);
        var product = await ProductAsync(admin, "buques");
        var order = await CheckoutAsync(customer, product);
        await DeliverAsync(admin, order.Id);

        var created = await factory.ForStore(slug).PostAsJsonAsync("/api/v1/reviews", new
        {
            productId = product,
            orderId = order.Id,
            accessToken = order.Token,
            rating = 5,
            text = "As flores duraram mais de uma semana, lindas!",
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        string reviewId;
        using (var body = await created.ReadJsonAsync())
        {
            reviewId = body.Data().GetProperty("review").GetProperty("id").GetString()!;
        }

        var approved = await admin.PatchAsync($"/api/v1/reviews/{reviewId}/approve", null);
        approved.StatusCode.ShouldBe(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        using (var body = await approved.ReadJsonAsync())
        {
            body.Data().GetProperty("review").GetProperty("pointsAwarded").GetInt32().ShouldBe(100); // texto longo, sem foto
        }

        (await admin.PatchAsync($"/api/v1/reviews/{reviewId}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.OK); // reaprovar não credita
        using var wallet = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync();
        wallet.Data().GetProperty("account").GetProperty("pointsBalance").GetInt64().ShouldBe(100);
    }

    [Fact]
    public async Task Program_update_validates_the_new_fields_and_keeps_what_was_not_sent()
    {
        var (_, admin) = await StoreAsync();
        await ConfigureAsync(admin, new { automation = new { winBackPercent = 15, winBackAfterDays = 90 }, pointsExpiryDays = 0 });
        await ConfigureAsync(admin, new { cashbackPercent = 7 });

        using (var program = await (await admin.GetAsync("/api/v1/loyalty/program")).ReadJsonAsync())
        {
            var p = program.Data().GetProperty("program");
            p.GetProperty("automation").GetProperty("winBackPercent").GetInt32().ShouldBe(15);
            p.GetProperty("automation").GetProperty("winBackAfterDays").GetInt32().ShouldBe(90);
            p.GetProperty("automation").GetProperty("occasionReminderDays").GetInt32().ShouldBe(7); // não enviado: mantém o padrão
            p.GetProperty("pointsExpiryDays").GetInt32().ShouldBe(0);
            p.GetProperty("referralPoints").GetInt32().ShouldBe(300);
        }

        (await admin.PutAsJsonAsync("/api/v1/loyalty/program", new { automation = new { winBackAfterDays = 5 } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/v1/loyalty/program", new { cashbackByCategory = new[] { new { categoryId = "buques", percent = 5 }, new { categoryId = "buques", percent = 7 } } }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/v1/loyalty/program", new { pointsPerBrl = 101 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // ── Apoio ────────────────────────────────────────────────────────────

    private sealed record PlacedOrder(string Id, string Token);

    private async Task DrainAsync()
    {
        var processor = factory.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }
    }

    private async Task<(string Slug, HttpClient Admin)> StoreAsync()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        return (slug, factory.ForStore(slug, await factory.LoginStaffAsync(slug, email)));
    }

    private static async Task ConfigureAsync(HttpClient admin, object body)
    {
        var response = await admin.PutAsJsonAsync("/api/v1/loyalty/program", body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<HttpClient> CustomerAsync(string slug)
    {
        var shopper = factory.ForStore(slug);
        (await shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Bia Pontos", email = Buyer, password = "senha1234", phone = "11999990000" }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        using var login = await (await shopper.PostAsJsonAsync("/api/v1/auth/login", new { email = Buyer, password = "senha1234" })).ReadJsonAsync();
        return factory.ForStore(slug, login.Data().GetProperty("accessToken").GetString());
    }

    private static async Task<Guid> AccountIdAsync(HttpClient customer)
    {
        using var wallet = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync();
        return Guid.Parse(wallet.Data().GetProperty("account").GetProperty("id").GetString()!);
    }

    private static async Task<string> ProductAsync(HttpClient admin, string category)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category,
            price = 10_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 10,
            isActive = true,
            isFeatured = false,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("product").GetProperty("id").GetString()!;
    }

    private static async Task<PlacedOrder> CheckoutAsync(HttpClient client, string productId)
    {
        var response = await client.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Bia Pontos",
            customerPhone = "(11) 99999-0000",
            customerEmail = Buyer,
            items = new[] { new { productId, quantity = 1 } },
            deliveryMethod = "retirada",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var order = body.Data().GetProperty("order");
        return new PlacedOrder(order.GetProperty("id").GetString()!, order.GetProperty("accessToken").GetString()!);
    }

    private static async Task DeliverAsync(HttpClient admin, string orderId)
    {
        var response = await admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "entregue" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }
}
