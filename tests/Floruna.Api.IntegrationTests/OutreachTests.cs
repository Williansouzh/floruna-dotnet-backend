using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Abstractions;
using Floruna.Infrastructure.Loyalty;
using Floruna.Infrastructure.Outbox;
using Floruna.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>
/// Réguas de relacionamento (paridade com os crons do Nest): o job marca e a outbox envia, uma vez por fato.
/// A API de teste das réguas roda com o relógio no meio do dia de São Paulo (marketing não sai de madrugada);
/// o relógio só anda para a frente, então o que a API normal grava fica no passado para ela.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class OutreachTests(FlorunaApiFactory factory) : IDisposable
{
    private readonly CapturingEmailTransport _mail = new();
    private readonly NoonClock _clock = new();
    private WebApplicationFactory<Program>? _api;

    private WebApplicationFactory<Program> Api => _api ??= factory.WithEmail(_mail)
        .WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(_clock)));

    private DateTimeOffset Now => _clock.GetUtcNow();

    public void Dispose() => _api?.Dispose();

    [Fact]
    public async Task Unpaid_order_gets_one_payment_reminder_whose_link_opens_the_order_and_carries_the_personal_coupon()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new { enabled = true, requireOptIn = false, maxTotalDiscountPercent = 20, automation = new { abandonedCartPercent = 30, abandonedCartValidDays = 3 } });
        var buyer = Buyer();
        var order = await CheckoutAsync(factory.ForStore(slug), await ProductAsync(admin), buyer);
        await SqlAsync($"UPDATE orders SET created_at = {Now.AddHours(-2)}, payment_deadline = {Now.AddHours(1)} WHERE id = {Guid.Parse(order.Id)}");

        await RunAsync();
        await RunAsync(); // marcado: a próxima passada não repete
        var mail = await _mail.WaitForAsync(buyer, m => m.Subject.Contains("te esperando", StringComparison.Ordinal));
        _mail.CountTo(buyer, m => m.Subject.Contains("te esperando", StringComparison.Ordinal)).ShouldBe(1);

        var token = Token().Match(mail.TextBody).Groups[1].Value;
        mail.TextBody.ShouldContain($"/checkout/sucesso/{order.Id}?token=");
        (await factory.ForStore(slug).GetAsync($"/api/v1/orders/{order.Id}?token={token}")).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Cupom pessoal, de uso único, preso ao teto do programa (30% pedido, 20% de teto).
        var code = CouponCode().Match(mail.TextBody).Value;
        code.ShouldStartWith("VOLTE");
        (await ScalarAsync($"SELECT count(*) AS \"Value\" FROM coupons WHERE code = {code} AND value = 20 AND max_uses = 1 AND target_email = {buyer} AND auto_generated AND rule_type = 'abandoned_cart'")).ShouldBe(1);
    }

    [Fact]
    public async Task A_week_after_delivery_the_buyer_is_invited_to_review_and_the_link_token_works()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new { enabled = true, requireOptIn = false });
        var buyer = Buyer();
        var product = await ProductAsync(admin);
        var order = await CheckoutAsync(factory.ForStore(slug), product, buyer);
        await DeliverAsync(admin, order.Id);
        await SqlAsync($"UPDATE orders SET delivered_at = {Now.AddDays(-8)} WHERE id = {Guid.Parse(order.Id)}");

        await RunAsync();
        await RunAsync();
        var mail = await _mail.WaitForAsync(buyer, m => m.TextBody.Contains("/avaliar/", StringComparison.Ordinal));
        _mail.CountTo(buyer, m => m.TextBody.Contains("/avaliar/", StringComparison.Ordinal)).ShouldBe(1);
        mail.TextBody.ShouldContain("200 pontos"); // até o teto da tabela (foto + texto longo)

        var created = await factory.ForStore(slug).PostAsJsonAsync("/api/v1/reviews", new
        {
            productId = product,
            orderId = order.Id,
            accessToken = Token().Match(mail.TextBody).Groups[1].Value,
            rating = 5,
            text = "Lindas!",
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Promotion_to_a_tier_with_benefits_is_announced_once()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new
        {
            enabled = true,
            requireOptIn = false,
            tiers = new[] { new { key = "semente", name = "Semente", minOrders = 1, minFlowerKinds = 0, minSpent = 0, discountPercent = 5, freeShipping = false } },
        });
        var buyer = Buyer();
        var order = await CheckoutAsync(factory.ForStore(slug), await ProductAsync(admin), buyer);
        await DeliverAsync(admin, order.Id);
        await DrainAsync();
        await DrainAsync();

        var mail = await _mail.WaitForAsync(buyer, m => m.Subject.Contains("Semente", StringComparison.Ordinal));
        mail.TextBody.ShouldContain("5% de desconto");
        mail.TextBody.ShouldNotContain("<b>");
        _mail.CountTo(buyer, m => m.Subject.Contains("Semente", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Opted_in_customer_hears_about_expiring_cashback_win_back_and_registered_dates_once_each()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new
        {
            enabled = true,
            cashbackPercent = 10,
            cashbackMinRedemption = 100,
            maxTotalDiscountPercent = 30,
            automation = new { winBackPercent = 15, winBackAfterDays = 30, winBackValidDays = 10, occasionPercent = 5, occasionReminderDays = 7, occasionValidDays = 14 },
        });
        var buyer = Buyer();
        var customer = await CustomerAsync(slug, buyer);
        (await customer.PostAsync("/api/v1/loyalty/me/opt-in", null)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var order = await CheckoutAsync(customer, await ProductAsync(admin), buyer);
        await DeliverAsync(admin, order.Id);
        await DrainAsync(); // credita R$ 10,00 de cashback

        await SqlAsync($"UPDATE loyalty_entries SET expires_at = {Now.AddDays(3)} WHERE remaining > 0 AND currency = 'Cashback' AND account_id IN (SELECT id FROM loyalty_accounts WHERE email = {buyer})");
        await SqlAsync($"UPDATE loyalty_accounts SET last_activity_at = {Now.AddDays(-40)} WHERE email = {buyer}");
        (await admin.PostAsJsonAsync("/api/v1/crm/reminders", new
        {
            customerEmail = buyer,
            customerName = "Bia Régua",
            occasion = "aniversario",
            nextDate = Now.AddDays(5).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            yearly = true,
        })).StatusCode.ShouldBe(HttpStatusCode.Created);
        var before = _mail.CountTo(buyer); // confirmação e "entregue"

        await RunAsync();
        await RunAsync();

        (await _mail.WaitForAsync(buyer, m => m.Subject.Contains("vence", StringComparison.Ordinal))).Subject.ShouldContain("R$ 10,00");
        var winBack = await _mail.WaitForAsync(buyer, m => m.TextBody.Contains("SAUDADE", StringComparison.Ordinal));
        winBack.TextBody.ShouldContain("15% de desconto");
        var occasion = await _mail.WaitForAsync(buyer, m => m.Subject.Contains("um aniversário", StringComparison.Ordinal));
        occasion.TextBody.ShouldContain("DATA");
        _mail.CountTo(buyer).ShouldBe(before + 3);
    }

    [Fact]
    public async Task Without_opt_in_no_marketing_email_goes_out()
    {
        var (slug, admin) = await StoreAsync();
        await ConfigureAsync(admin, new { enabled = true, cashbackPercent = 10, cashbackMinRedemption = 100, automation = new { winBackPercent = 15, winBackAfterDays = 30 } });
        var buyer = Buyer();
        (await admin.PostAsJsonAsync("/api/v1/crm/reminders", new
        {
            customerEmail = buyer,
            customerName = "Sem Adesão",
            occasion = "casamento",
            nextDate = Now.AddDays(5).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            yearly = false,
        })).StatusCode.ShouldBe(HttpStatusCode.Created);

        await RunAsync();
        _mail.AnySentTo(buyer).ShouldBeFalse();
    }

    // ── Apoio ────────────────────────────────────────────────────────────

    private sealed record PlacedOrder(string Id, string Token);

    /// <summary>Hoje (ou amanhã) ao meio-dia de São Paulo: nunca antes do relógio real.</summary>
    private sealed class NoonClock : TimeProvider
    {
        private readonly TimeSpan _shift = ShiftToNoon(DateTimeOffset.UtcNow);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _shift;

        private static TimeSpan ShiftToNoon(DateTimeOffset utc) => TimeSpan.FromHours((12 - utc.ToOffset(TimeSpan.FromHours(-3)).Hour + 24) % 24);
    }

    private static string Buyer() => $"regua-{Guid.NewGuid():N}@cliente.com.br";

    /// <summary>O job passa por TODAS as lojas do banco compartilhado: as asserções olham só os e-mails deste teste.</summary>
    private async Task RunAsync()
    {
        await Api.Services.GetRequiredService<LoyaltyOutreachJob>().RunOnceAsync(CancellationToken.None);
        await DrainAsync();
    }

    private async Task DrainAsync()
    {
        var processor = Api.Services.GetRequiredService<OutboxProcessor>();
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

    private async Task<HttpClient> CustomerAsync(string slug, string email)
    {
        var shopper = factory.ForStore(slug);
        (await shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Bia Régua", email, password = "senha1234", phone = "11999990000" }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        using var login = await (await shopper.PostAsJsonAsync("/api/v1/auth/login", new { email, password = "senha1234" })).ReadJsonAsync();
        return factory.ForStore(slug, login.Data().GetProperty("accessToken").GetString());
    }

    private static async Task<string> ProductAsync(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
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

    private static async Task<PlacedOrder> CheckoutAsync(HttpClient client, string productId, string email)
    {
        var response = await client.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Bia Régua",
            customerPhone = "(11) 99999-0000",
            customerEmail = email,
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

    private async Task SqlAsync(FormattableString sql)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database.ExecuteSqlAsync(sql);
    }

    private async Task<long> ScalarAsync(FormattableString sql)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Database.SqlQuery<long>(sql).SingleAsync();
    }

    [GeneratedRegex("token=([0-9a-f]+)")]
    private static partial Regex Token();

    [GeneratedRegex(@"\b(VOLTE|SAUDADE|DATA)[0-9A-F]{6}\b")]
    private static partial Regex CouponCode();
}
