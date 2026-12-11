using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Clube das Flores e propostas de evento, com os recebíveis que geram no financeiro.</summary>
[Collection(ApiCollection.Name)]
public sealed class CommercialTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Subscription_freezes_the_price_and_first_activation_creates_one_receivable()
    {
        var (slug, admin) = await StoreAsync();
        using var plan = await (await admin.PostAsJsonAsync("/api/v1/commercial/admin/plans", new { name = "Clube Mensal", price = 12_000, frequency = "monthly" })).ReadJsonAsync();
        var planId = plan.Data().GetProperty("id").GetString();
        await admin.PostAsJsonAsync("/api/v1/commercial/admin/plans", new { name = "Inativo", price = 1_000, frequency = "weekly", active = false });

        var shopper = factory.ForStore(slug);
        using (var plans = await (await shopper.GetAsync("/api/v1/commercial/subscription-plans")).ReadJsonAsync())
        {
            plans.Data().EnumerateArray().Select(p => p.GetProperty("name").GetString()).ShouldBe(["Clube Mensal"]);
        }

        var subscribed = await shopper.PostAsJsonAsync("/api/v1/commercial/subscriptions", new { planId, customerName = "Ana", customerEmail = "Ana@X.com", customerPhone = "11999990000" });
        subscribed.StatusCode.ShouldBe(HttpStatusCode.Created, await subscribed.Content.ReadAsStringAsync());
        using var subscription = await subscribed.ReadJsonAsync();
        subscription.Data().GetProperty("status").GetString().ShouldBe("pending");
        subscription.Data().GetProperty("priceCents").GetInt64().ShouldBe(12_000);
        var id = subscription.Data().GetProperty("id").GetString();

        (await admin.PatchAsync($"/api/v1/commercial/admin/subscriptions/{id}/active", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PatchAsync($"/api/v1/commercial/admin/subscriptions/{id}/paused", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var resumed = await (await admin.PatchAsync($"/api/v1/commercial/admin/subscriptions/{id}/active", null)).ReadJsonAsync())
        {
            resumed.Data().GetProperty("status").GetString().ShouldBe("active");
            resumed.Data().GetProperty("pausedAt").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }

        (await admin.PatchAsync($"/api/v1/commercial/admin/subscriptions/{id}/bogus", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var receivables = await (await admin.GetAsync("/api/v1/finance/entries?direction=receivable")).ReadJsonAsync();
        var entry = receivables.Data().EnumerateArray().Single();
        entry.GetProperty("origin").GetProperty("type").GetString().ShouldBe("subscription");
        entry.GetProperty("netAmount").GetInt64().ShouldBe(12_000);

        using var metrics = await (await admin.GetAsync("/api/v1/commercial/admin/club-metrics")).ReadJsonAsync();
        metrics.Data().GetProperty("activeSubscribers").GetInt64().ShouldBe(1);
        metrics.Data().GetProperty("mrrCents").GetInt64().ShouldBe(12_000);
        metrics.Data().GetProperty("churnRate").GetDouble().ShouldBe(0);
    }

    [Fact]
    public async Task Approved_proposal_becomes_a_receivable_due_on_the_event_date_once()
    {
        var (_, admin) = await StoreAsync();
        var created = await admin.PostAsJsonAsync("/api/v1/commercial/admin/proposals", new
        {
            title = "Casamento Ana e Bia",
            customerName = "Ana",
            customerEmail = "ana@x.com",
            eventDate = "2027-04-10",
            items = new[] { new { description = "Arranjo de mesa", quantity = 10, unitPrice = 15_000, frozenUnitCost = 6_000 } },
            discount = 10_000,
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var proposal = await created.ReadJsonAsync();
        var id = proposal.Data().GetProperty("id").GetString();
        proposal.Data().GetProperty("items")[0].GetProperty("frozenUnitCost").GetInt64().ShouldBe(6_000);

        (await admin.PatchAsync($"/api/v1/commercial/admin/proposals/{id}/approved", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PatchAsync($"/api/v1/commercial/admin/proposals/{id}/approved", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var receivables = await (await admin.GetAsync("/api/v1/finance/entries?direction=receivable")).ReadJsonAsync();
        var entry = receivables.Data().EnumerateArray().Single();
        entry.GetProperty("netAmount").GetInt64().ShouldBe(140_000);
        entry.GetProperty("dueDate").GetString()!.ShouldStartWith("2027-04-10");
        entry.GetProperty("description").GetString().ShouldBe("Casamento Ana e Bia");

        using var overview = await (await admin.GetAsync("/api/v1/commercial/admin")).ReadJsonAsync();
        overview.Data().GetProperty("proposals")[0].GetProperty("status").GetString().ShouldBe("approved");
    }

    [Fact]
    public async Task Stores_are_isolated_and_admin_routes_require_staff()
    {
        var (slug, admin) = await StoreAsync();
        using var plan = await (await admin.PostAsJsonAsync("/api/v1/commercial/admin/plans", new { name = "Clube", price = 5_000, frequency = "weekly" })).ReadJsonAsync();
        var planId = plan.Data().GetProperty("id").GetString();

        var (otherSlug, other) = await StoreAsync();
        (await factory.ForStore(otherSlug).PostAsJsonAsync("/api/v1/commercial/subscriptions", new { planId, customerName = "Eva", customerEmail = "eva@x.com", customerPhone = "11" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var overview = await (await other.GetAsync("/api/v1/commercial/admin")).ReadJsonAsync();
        overview.Data().GetProperty("plans").GetArrayLength().ShouldBe(0);
        (await factory.ForStore(slug).GetAsync("/api/v1/commercial/admin")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<(string Slug, HttpClient Admin)> StoreAsync()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        return (slug, factory.ForStore(slug, await factory.LoginStaffAsync(slug, email)));
    }
}
