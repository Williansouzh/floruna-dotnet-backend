using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Storefront;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>O que a vitrine pública e a home chamam: campanhas, avaliações, retirada, números, arranjo do dia, janelas e cliente.</summary>
[Collection(ApiCollection.Name)]
public sealed class StorefrontTests(FlorunaApiFactory factory)
{
    // ── Campanhas ────────────────────────────────────────────────────────

    [Fact]
    public async Task Active_campaign_is_empty_until_a_published_campaign_is_inside_its_window()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        using (var none = await (await shopper.GetAsync("/api/v1/campaigns/active")).ReadJsonAsync())
        {
            none.Data().GetProperty("campaign").ValueKind.ShouldBe(JsonValueKind.Null);
            none.Data().GetProperty("products").GetArrayLength().ShouldBe(0);
        }

        await CreateCampaignAsync(admin, "Rascunho", published: false);
        await CreateCampaignAsync(admin, "Futura", published: true, startsInDays: 2, endsInDays: 4);
        await CreateCampaignAsync(admin, "Encerrada", published: true, startsInDays: -5, endsInDays: -2);
        using (var still = await (await shopper.GetAsync("/api/v1/campaigns/active")).ReadJsonAsync())
        {
            still.Data().GetProperty("campaign").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        await CreateCampaignAsync(admin, "Dia das Mães", published: true);
        using var active = await (await shopper.GetAsync("/api/v1/campaigns/active")).ReadJsonAsync();
        var campaign = active.Data().GetProperty("campaign");
        campaign.GetProperty("name").GetString().ShouldBe("Dia das Mães");
        campaign.GetProperty("slug").GetString().ShouldBe("dia-das-maes");
        campaign.GetProperty("state").GetString().ShouldBe("active");
        campaign.GetProperty("isActiveNow").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Active_campaign_carries_curated_products_in_order_without_cost_and_only_active_ones()
    {
        var (slug, admin) = await AdminAsync();
        var first = await ProductAsync(admin, stock: 3);
        var second = await ProductAsync(admin, stock: 3);
        var hidden = await ProductAsync(admin, stock: 3, isActive: false);
        await CreateCampaignAsync(admin, "Namorados", published: true, productIds: [second, hidden, first, Guid.NewGuid().ToString()]);

        using var active = await (await factory.ForStore(slug).GetAsync("/api/v1/campaigns/active")).ReadJsonAsync();

        var products = active.Data().GetProperty("products").EnumerateArray().ToList();
        products.Select(p => p.GetProperty("id").GetString()).ShouldBe([second, first]);
        products.Count(p => p.TryGetProperty("cost", out _)).ShouldBe(0);
    }

    [Fact]
    public async Task When_campaigns_overlap_the_one_ending_first_wins()
    {
        var (slug, admin) = await AdminAsync();
        await CreateCampaignAsync(admin, "Longa", published: true, startsInDays: -1, endsInDays: 30);
        await CreateCampaignAsync(admin, "Urgente", published: true, startsInDays: -1, endsInDays: 2);

        using var active = await (await factory.ForStore(slug).GetAsync("/api/v1/campaigns/active")).ReadJsonAsync();

        active.Data().GetProperty("campaign").GetProperty("name").GetString().ShouldBe("Urgente");
    }

    [Fact]
    public async Task Campaign_landing_by_slug_only_resolves_when_active_now()
    {
        var (slug, admin) = await AdminAsync();
        await CreateCampaignAsync(admin, "Páscoa", published: true);
        await CreateCampaignAsync(admin, "Natal", published: false);
        var shopper = factory.ForStore(slug);

        (await shopper.GetAsync("/api/v1/campaigns/slug/pascoa")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await shopper.GetAsync("/api/v1/campaigns/slug/natal")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await shopper.GetAsync("/api/v1/campaigns/slug/nao-existe")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Campaign_admin_crud_validates_input_and_keeps_slugs_unique_per_store()
    {
        var (slugA, adminA) = await AdminAsync();
        var (_, adminB) = await AdminAsync();
        var created = await CreateCampaignAsync(adminA, "Black Friday", published: false);
        var id = created.GetProperty("id").GetString();

        (await adminA.PostAsJsonAsync("/api/v1/campaigns", CampaignBody("Black Friday", true))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await adminB.PostAsJsonAsync("/api/v1/campaigns", CampaignBody("Black Friday", true))).StatusCode.ShouldBe(HttpStatusCode.Created); // outra loja
        (await adminA.PostAsJsonAsync("/api/v1/campaigns", CampaignBody("Fim antes do início", true, startsInDays: 3, endsInDays: 1))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await adminA.PostAsJsonAsync("/api/v1/campaigns", new { name = "X", startsAt = "ontem", endsAt = "amanhã" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await adminA.PostAsJsonAsync("/api/v1/campaigns", CampaignBody("Cor errada", true, accentColor: "azul"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var updated = await adminA.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { published = true, heroTitle = "Tudo com 30%" });
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
        using (var body = await updated.ReadJsonAsync())
        {
            var campaign = body.Data().GetProperty("campaign");
            campaign.GetProperty("heroTitle").GetString().ShouldBe("Tudo com 30%");
            campaign.GetProperty("slug").GetString().ShouldBe("black-friday"); // sem nome novo, o endereço fica
            campaign.GetProperty("state").GetString().ShouldBe("active");
        }

        var renamed = await adminA.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { name = "Cyber Monday" });
        using (var body = await renamed.ReadJsonAsync())
        {
            body.Data().GetProperty("campaign").GetProperty("slug").GetString().ShouldBe("cyber-monday"); // nome novo, endereço novo
        }

        using (var list = await (await adminA.GetAsync("/api/v1/campaigns")).ReadJsonAsync())
        {
            list.Data().GetProperty("campaigns").GetArrayLength().ShouldBe(1);
        }

        (await adminB.GetAsync($"/api/v1/campaigns/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound); // isolamento entre lojas
        (await adminA.GetAsync($"/api/v1/campaigns/{id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var removed = await adminA.DeleteAsync($"/api/v1/campaigns/{id}");
        removed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await adminA.DeleteAsync($"/api/v1/campaigns/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.ForStore(slugA).GetAsync("/api/v1/campaigns")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Campaign_layout_defaults_to_padrao_can_be_switched_to_em_flor_and_rejects_unknown_values()
    {
        var (slug, admin) = await AdminAsync();

        // Sem layout no pedido (como todo cliente que já existia): continua o banner de sempre.
        var created = await CreateCampaignAsync(admin, "Dia das Mães", published: true);
        created.GetProperty("layout").GetString().ShouldBe("padrao");
        var id = created.GetProperty("id").GetString();

        var toFlower = await admin.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { layout = "em_flor" });
        toFlower.StatusCode.ShouldBe(HttpStatusCode.OK, await toFlower.Content.ReadAsStringAsync());
        using (var body = await toFlower.ReadJsonAsync())
        {
            body.Data().GetProperty("campaign").GetProperty("layout").GetString().ShouldBe("em_flor");
        }

        // A vitrine pública recebe o layout junto da campanha ativa.
        using (var active = await (await factory.ForStore(slug).GetAsync("/api/v1/campaigns/active")).ReadJsonAsync())
        {
            active.Data().GetProperty("campaign").GetProperty("layout").GetString().ShouldBe("em_flor");
        }

        // Editar outro campo não derruba o layout escolhido.
        var retitled = await admin.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { heroTitle = "Para quem floresce o mundo" });
        using (var body = await retitled.ReadJsonAsync())
        {
            body.Data().GetProperty("campaign").GetProperty("layout").GetString().ShouldBe("em_flor");
        }

        (await admin.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { layout = "imersivo" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/v1/campaigns/{id}", new { layout = "EM_FLOR" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/v1/campaigns", new { name = "Natal", startsAt = DateTimeOffset.UtcNow.ToString("O"), endsAt = DateTimeOffset.UtcNow.AddDays(3).ToString("O"), layout = "nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var after = await (await admin.GetAsync($"/api/v1/campaigns/{id}")).ReadJsonAsync();
        after.Data().GetProperty("campaign").GetProperty("layout").GetString().ShouldBe("em_flor"); // recusa não altera nada
    }

    // ── Avaliações ───────────────────────────────────────────────────────

    [Fact]
    public async Task Review_requires_a_delivered_order_the_right_token_and_a_product_from_the_order()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        var product = await ProductAsync(admin, stock: 5);
        var other = await ProductAsync(admin, stock: 5);
        var (orderId, token) = await OrderAsync(shopper, product);

        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token))).StatusCode.ShouldBe(HttpStatusCode.BadRequest); // ainda não entregue
        await DeliverAsync(admin, orderId);
        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, "token-errado-123"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, "nao-e-id", token))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(other, orderId, token))).StatusCode.ShouldBe(HttpStatusCode.BadRequest); // produto fora do pedido
        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token, rating: 6))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token, occasion: "inventada"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var ok = await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token, text: "Lindas!", occasion: "maes"));
        ok.StatusCode.ShouldBe(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        using (var body = await ok.ReadJsonAsync())
        {
            var review = body.Data().GetProperty("review");
            review.GetProperty("customerName").GetString().ShouldBe("Cliente Teste"); // o nome vem do PEDIDO
            review.GetProperty("isApproved").GetBoolean().ShouldBeFalse();
            review.TryGetProperty("customerEmail", out _).ShouldBeFalse();
        }

        (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token))).StatusCode.ShouldBe(HttpStatusCode.Conflict); // uma por produto e pedido
    }

    [Fact]
    public async Task Order_for_review_lists_items_occasions_and_what_was_already_reviewed()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        var product = await ProductAsync(admin, stock: 5);
        var (orderId, token) = await OrderAsync(shopper, product);
        await DeliverAsync(admin, orderId);
        await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token));

        (await shopper.GetAsync($"/api/v1/reviews/order/{orderId}?token=errado-errado")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await shopper.GetAsync($"/api/v1/reviews/order/{orderId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await shopper.GetAsync($"/api/v1/reviews/order/nao-e-id?token={token}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var body = await (await shopper.GetAsync($"/api/v1/reviews/order/{orderId}?token={token}")).ReadJsonAsync();
        body.Data().GetProperty("deliverable").GetBoolean().ShouldBeTrue();
        body.Data().GetProperty("customerName").GetString().ShouldBe("Cliente Teste");
        body.Data().GetProperty("items")[0].GetProperty("reviewed").GetBoolean().ShouldBeTrue();
        body.Data().GetProperty("occasions").GetArrayLength().ShouldBe(10);
        body.Data().GetProperty("occasions")[3].GetProperty("label").GetString().ShouldBe("Dia das Mães");
    }

    [Fact]
    public async Task Moderation_flow_approve_reply_pin_feature_stats_and_reject()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        var product = await ProductAsync(admin, stock: 9);
        var reviews = new List<string>();
        foreach (var (rating, text, occasion) in new[] { (5, "Perfeito", "maes"), (3, "Ok", "maes"), (4, "Muito bom", "namoro") })
        {
            var (orderId, token) = await OrderAsync(shopper, product);
            await DeliverAsync(admin, orderId);
            using var created = await (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token, rating, text, occasion))).ReadJsonAsync();
            reviews.Add(created.Data().GetProperty("review").GetProperty("id").GetString()!);
        }

        // Pendentes não aparecem para o público, nem contam.
        var publicResponse = await shopper.GetAsync($"/api/v1/reviews/product/{product}");
        publicResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await publicResponse.Content.ReadAsStringAsync());
        using (var publicList = await publicResponse.ReadJsonAsync())
        {
            publicList.Data().GetProperty("total").GetInt32().ShouldBe(0);
        }

        (await shopper.GetAsync("/api/v1/reviews/pending")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using (var pending = await (await admin.GetAsync("/api/v1/reviews/pending")).ReadJsonAsync())
        {
            pending.Data().GetProperty("total").GetInt32().ShouldBe(3);
            pending.Data().GetProperty("reviews")[0].GetProperty("customerEmail").GetString().ShouldBe("cliente@teste.com.br"); // a equipe vê
        }

        using (var none = await (await shopper.GetAsync("/api/v1/reviews/featured")).ReadJsonAsync())
        {
            none.Data().GetProperty("review").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        foreach (var id in reviews)
        {
            (await admin.PatchAsync($"/api/v1/reviews/{id}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await admin.PatchAsync($"/api/v1/reviews/{reviews[0]}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.OK); // reaprovar é inofensivo
        using (var approved = await (await admin.GetAsync("/api/v1/reviews/approved")).ReadJsonAsync())
        {
            approved.Data().GetProperty("total").GetInt32().ShouldBe(3);
        }

        using (var stats = await (await shopper.GetAsync($"/api/v1/reviews/product/{product}/stats")).ReadJsonAsync())
        {
            stats.Data().GetProperty("average").GetDecimal().ShouldBe(4m);
            stats.Data().GetProperty("count").GetInt32().ShouldBe(3);
        }

        using (var featured = await (await shopper.GetAsync("/api/v1/reviews/featured")).ReadJsonAsync())
        {
            var review = featured.Data().GetProperty("review");
            review.GetProperty("text").GetString().ShouldBe("Perfeito");
            review.TryGetProperty("customerEmail", out _).ShouldBeFalse(); // a vitrine nunca vê o e-mail
        }

        (await admin.PatchAsJsonAsync($"/api/v1/reviews/{reviews[1]}/reply", new { reply = "Obrigada pelo carinho!" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PatchAsJsonAsync($"/api/v1/reviews/{reviews[1]}/reply", new { reply = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PatchAsync($"/api/v1/reviews/{reviews[1]}/pin", null)).StatusCode.ShouldBe(HttpStatusCode.OK); // corpo vazio fixa, como no Nest

        using (var listed = await (await shopper.GetAsync($"/api/v1/reviews/product/{product}")).ReadJsonAsync())
        {
            listed.Data().GetProperty("total").GetInt32().ShouldBe(3);
            listed.Data().GetProperty("pages").GetInt32().ShouldBe(1);
            listed.Data().GetProperty("average").GetDecimal().ShouldBe(4m);
            var items = listed.Data().GetProperty("reviews").EnumerateArray().ToList();
            items[0].GetProperty("id").GetString().ShouldBe(reviews[1]); // a fixada vem primeiro
            items[0].GetProperty("adminReply").GetString().ShouldBe("Obrigada pelo carinho!");
            var facets = listed.Data().GetProperty("occasionFacets").EnumerateArray().Select(f => (f.GetProperty("occasion").GetString(), f.GetProperty("count").GetInt32())).ToList();
            facets.ShouldBe([("maes", 2), ("namoro", 1)]);
        }

        using (var filtered = await (await shopper.GetAsync($"/api/v1/reviews/product/{product}?occasion=namoro")).ReadJsonAsync())
        {
            filtered.Data().GetProperty("total").GetInt32().ShouldBe(1);
        }

        (await admin.PatchAsJsonAsync($"/api/v1/reviews/{reviews[1]}/pin", new { pinned = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.DeleteAsync($"/api/v1/reviews/{reviews[2]}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/v1/reviews/{reviews[2]}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PatchAsync($"/api/v1/reviews/{Guid.NewGuid()}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var after = await (await shopper.GetAsync($"/api/v1/reviews/product/{product}/stats")).ReadJsonAsync();
        after.Data().GetProperty("count").GetInt32().ShouldBe(2);
        after.Data().GetProperty("average").GetDecimal().ShouldBe(4m);
    }

    [Fact]
    public async Task Reviews_of_unknown_or_malformed_products_are_empty_and_stores_are_isolated()
    {
        var (slugA, adminA) = await AdminAsync();
        var (slugB, _) = await AdminAsync();
        var product = await ProductAsync(adminA, stock: 2);
        var shopperA = factory.ForStore(slugA);
        var (orderId, token) = await OrderAsync(shopperA, product);
        await DeliverAsync(adminA, orderId);
        using (var created = await (await shopperA.PostAsJsonAsync("/api/v1/reviews", Review(product, orderId, token))).ReadJsonAsync())
        {
            await adminA.PatchAsync($"/api/v1/reviews/{created.Data().GetProperty("review").GetProperty("id").GetString()}/approve", null);
        }

        using (var malformed = await (await shopperA.GetAsync("/api/v1/reviews/product/abc")).ReadJsonAsync())
        {
            malformed.Data().GetProperty("total").GetInt32().ShouldBe(0);
        }

        using (var stats = await (await shopperA.GetAsync("/api/v1/reviews/product/abc/stats")).ReadJsonAsync())
        {
            stats.Data().GetProperty("count").GetInt32().ShouldBe(0);
        }

        using var other = await (await factory.ForStore(slugB).GetAsync("/api/v1/reviews/featured")).ReadJsonAsync();
        other.Data().GetProperty("review").ValueKind.ShouldBe(JsonValueKind.Null);
        (await factory.ForStore(slugB).GetAsync($"/api/v1/reviews/order/{orderId}?token={token}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // ── Números, arranjo do dia, janelas, cliente ───────────────────────

    [Fact]
    public async Task Storefront_stats_count_delivered_orders_distinct_customers_active_products_and_rating()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        using (var empty = await (await shopper.GetAsync("/api/v1/storefront-stats")).ReadJsonAsync())
        {
            empty.Data().GetProperty("deliveredOrders").GetInt32().ShouldBe(0);
            empty.Data().GetProperty("rating").GetProperty("average").GetDecimal().ShouldBe(0);
        }

        var product = await ProductAsync(admin, stock: 9);
        await ProductAsync(admin, stock: 1, isActive: false);
        var (first, firstToken) = await OrderAsync(shopper, product, phone: "(11) 91111-1111");
        var (second, _) = await OrderAsync(shopper, product, phone: "(11) 91111-1111");
        var (third, _) = await OrderAsync(shopper, product, phone: "(11) 92222-2222");
        await OrderAsync(shopper, product, phone: "(11) 93333-3333"); // pendente: não conta
        foreach (var id in new[] { first, second, third })
        {
            await DeliverAsync(admin, id);
        }

        using (var created = await (await shopper.PostAsJsonAsync("/api/v1/reviews", Review(product, first, firstToken, rating: 4))).ReadJsonAsync())
        {
            await admin.PatchAsync($"/api/v1/reviews/{created.Data().GetProperty("review").GetProperty("id").GetString()}/approve", null);
        }

        using var stats = await (await shopper.GetAsync("/api/v1/storefront-stats")).ReadJsonAsync();
        stats.Data().GetProperty("deliveredOrders").GetInt32().ShouldBe(3);
        stats.Data().GetProperty("customersServed").GetInt32().ShouldBe(2);
        stats.Data().GetProperty("activeProducts").GetInt32().ShouldBe(1);
        stats.Data().GetProperty("rating").GetProperty("average").GetDecimal().ShouldBe(4m);
        stats.Data().GetProperty("rating").GetProperty("count").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task Daily_pick_is_empty_without_a_valid_product_and_never_exposes_cost()
    {
        var (slug, tenantId, admin) = await AdminWithIdAsync();
        var shopper = factory.ForStore(slug);
        await AssertNoDailyPickAsync(shopper);

        var product = await ProductAsync(admin, stock: 4);
        await SetDailyPickAsync(slug, tenantId, Guid.Parse(product), cutoffHour: 0); // 00:00 de hoje já passou
        await AssertNoDailyPickAsync(shopper);

        await SetDailyPickAsync(slug, tenantId, Guid.Parse(product), cutoffHour: 23);
        var saoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        if (TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, saoPaulo).Hour < 23)
        {
            using var pick = await (await shopper.GetAsync("/api/v1/daily-pick")).ReadJsonAsync();
            pick.Data().GetProperty("product").GetProperty("id").GetString().ShouldBe(product);
            pick.Data().GetProperty("product").TryGetProperty("cost", out _).ShouldBeFalse();
            var until = DateTimeOffset.Parse(pick.Data().GetProperty("availableUntil").GetString()!);
            TimeZoneInfo.ConvertTime(until, saoPaulo).Hour.ShouldBe(23); // 23h no relógio DA LOJA
            until.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        }

        // Produto desativado some do ar, e a loja vizinha não vê o arranjo.
        (await admin.PutAsJsonAsync($"/api/v1/products/{product}", new { isActive = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertNoDailyPickAsync(shopper);
    }

    [Fact]
    public async Task Delivery_slots_report_capacity_reserved_blackouts_and_closed_windows()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        var date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10));

        (await shopper.GetAsync("/api/v1/delivery-slots")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await shopper.GetAsync("/api/v1/delivery-slots?date=2026-02-31")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using (var open = await (await shopper.GetAsync($"/api/v1/delivery-slots?date={date:yyyy-MM-dd}")).ReadJsonAsync())
        {
            var slots = open.Data().GetProperty("deliverySlots").EnumerateArray().ToList();
            slots.Select(s => s.GetProperty("window").GetString()).ShouldBe(["manha", "tarde", "noite"]);
            slots.ShouldAllBe(s => s.GetProperty("capacity").ValueKind == JsonValueKind.Null && !s.GetProperty("blocked").GetBoolean() && !s.GetProperty("closed").GetBoolean());
        }

        var rule = await admin.PostAsJsonAsync("/api/v1/delivery-capacity", new { kind = "date", date = date.ToString("yyyy-MM-dd"), window = "tarde", capacity = 3, cutoffMinutes = 60 });
        rule.StatusCode.ShouldBe(HttpStatusCode.Created, await rule.Content.ReadAsStringAsync());
        (await admin.PostAsJsonAsync("/api/v1/delivery-capacity", new { kind = "date", date = date.ToString("yyyy-MM-dd"), window = "noite", capacity = 0 })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/v1/delivery-capacity", new { kind = "blackout", date = date.ToString("yyyy-MM-dd"), window = "manha" })).EnsureSuccessStatusCode();

        using var body = await (await shopper.GetAsync($"/api/v1/delivery-slots?date={date:yyyy-MM-dd}&zipCode=00000")).ReadJsonAsync(); // CEP inválido cai na regra sem zona
        var bySlot = body.Data().GetProperty("deliverySlots").EnumerateArray().ToDictionary(s => s.GetProperty("window").GetString()!);
        bySlot["manha"].GetProperty("blocked").GetBoolean().ShouldBeTrue();
        bySlot["manha"].GetProperty("capacity").GetInt32().ShouldBe(0);
        bySlot["tarde"].GetProperty("capacity").GetInt32().ShouldBe(3);
        bySlot["tarde"].GetProperty("available").GetInt32().ShouldBe(3);
        bySlot["tarde"].GetProperty("reserved").GetInt32().ShouldBe(0);
        bySlot["tarde"].GetProperty("cutoffAt").GetString().ShouldEndWith("Z");
        bySlot["noite"].GetProperty("available").GetInt32().ShouldBe(0);

        using var past = await (await shopper.GetAsync("/api/v1/delivery-slots?date=2020-01-01")).ReadJsonAsync();
        past.Data().GetProperty("deliverySlots").EnumerateArray().ShouldAllBe(s => s.GetProperty("closed").GetBoolean());
    }

    [Fact]
    public async Task Customer_me_returns_the_profile_without_the_password_hash_and_is_customer_only()
    {
        var (slug, admin) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        (await shopper.GetAsync("/api/v1/customers/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await admin.GetAsync("/api/v1/customers/me")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await shopper.PostAsJsonAsync("/api/v1/auth/register", new { name = "Ana Cliente", email = "Ana@Cliente.com", password = "senha1234", phone = "11999990000" }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        using var login = await (await shopper.PostAsJsonAsync("/api/v1/auth/login", new { email = "ana@cliente.com", password = "senha1234" })).ReadJsonAsync();
        var customer = factory.ForStore(slug, login.Data().GetProperty("accessToken").GetString());

        using var me = await (await customer.GetAsync("/api/v1/customers/me")).ReadJsonAsync();
        var profile = me.Data().GetProperty("customer");
        profile.GetProperty("name").GetString().ShouldBe("Ana Cliente");
        profile.GetProperty("email").GetString().ShouldBe("ana@cliente.com");
        profile.GetProperty("phone").GetString().ShouldBe("11999990000");
        profile.GetProperty("locale").ValueKind.ShouldBe(JsonValueKind.Null);
        profile.TryGetProperty("passwordHash", out _).ShouldBeFalse();
    }

    // ── Pontos de retirada ───────────────────────────────────────────────

    [Fact]
    public async Task Pickup_points_public_list_shows_only_active_ones_and_admin_manages_them()
    {
        var (slug, admin) = await AdminAsync();
        var (_, adminB) = await AdminAsync();
        var shopper = factory.ForStore(slug);
        var centro = await CreatePickupAsync(admin, "Loja Centro", isActive: true);
        await CreatePickupAsync(admin, "Loja Antiga", isActive: false);

        using (var publicList = await (await shopper.GetAsync("/api/v1/pickup-points")).ReadJsonAsync())
        {
            publicList.Data().GetProperty("pickupPoints").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ShouldBe(["Loja Centro"]);
        }

        (await shopper.GetAsync("/api/v1/pickup-points/manage")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using (var manage = await (await admin.GetAsync("/api/v1/pickup-points/manage")).ReadJsonAsync())
        {
            manage.Data().GetProperty("pickupPoints").GetArrayLength().ShouldBe(2);
        }

        (await admin.PostAsJsonAsync("/api/v1/pickup-points", new { name = "X", street = "Rua", number = "1", neighborhood = "Centro", city = "SP", state = "SP", zipCode = "123" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var id = centro.GetProperty("id").GetString();
        var updated = await admin.PutAsJsonAsync($"/api/v1/pickup-points/{id}", new { hours = "Seg–Sex 9h–18h", isActive = false });
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
        using (var body = await updated.ReadJsonAsync())
        {
            body.Data().GetProperty("pickupPoint").GetProperty("hours").GetString().ShouldBe("Seg–Sex 9h–18h");
            body.Data().GetProperty("pickupPoint").GetProperty("name").GetString().ShouldBe("Loja Centro");
        }

        using (var none = await (await shopper.GetAsync("/api/v1/pickup-points")).ReadJsonAsync())
        {
            none.Data().GetProperty("pickupPoints").GetArrayLength().ShouldBe(0);
        }

        (await adminB.PutAsJsonAsync($"/api/v1/pickup-points/{id}", new { name = "Invadida" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await adminB.DeleteAsync($"/api/v1/pickup-points/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.DeleteAsync($"/api/v1/pickup-points/{id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.DeleteAsync($"/api/v1/pickup-points/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ── Vitrines de exemplo (landing da plataforma) ─────────────────────

    [Fact]
    public async Task Showcase_is_public_when_active_and_managed_only_by_superadmin()
    {
        var (slug, admin) = await AdminAsync();
        var superAdmin = await SuperAdminAsync();
        var shopper = factory.ForStore(slug);
        var marker = $"Vitrine {Guid.NewGuid():N}"[..20];

        (await admin.PostAsJsonAsync("/api/v1/showcase", new { storeName = marker, imageUrl = "https://cdn.test/a.webp" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await shopper.GetAsync("/api/v1/showcase/all")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await superAdmin.PostAsJsonAsync("/api/v1/showcase", new { storeName = marker, imageUrl = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var created = await superAdmin.PostAsJsonAsync("/api/v1/showcase", new { storeName = marker, imageUrl = "https://cdn.test/a.webp", order = 5 });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        string id;
        using (var body = await created.ReadJsonAsync())
        {
            id = body.Data().GetProperty("item").GetProperty("id").GetString()!;
            body.Data().GetProperty("item").GetProperty("active").GetBoolean().ShouldBeTrue();
            body.Data().GetProperty("item").GetProperty("mobileImageUrl").GetString().ShouldBe(string.Empty);
        }

        (await PublicNamesAsync(shopper)).ShouldContain(marker);
        (await superAdmin.PutAsJsonAsync($"/api/v1/showcase/{id}", new { active = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PublicNamesAsync(shopper)).ShouldNotContain(marker);
        using (var all = await (await superAdmin.GetAsync("/api/v1/showcase/all")).ReadJsonAsync())
        {
            all.Data().GetProperty("items").EnumerateArray().Select(i => i.GetProperty("storeName").GetString()).ShouldContain(marker);
        }

        (await superAdmin.PutAsJsonAsync($"/api/v1/showcase/{Guid.NewGuid()}", new { active = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await superAdmin.DeleteAsync($"/api/v1/showcase/{id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await superAdmin.DeleteAsync($"/api/v1/showcase/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ── Apoio ────────────────────────────────────────────────────────────

    private static async Task<List<string?>> PublicNamesAsync(HttpClient client)
    {
        using var body = await (await client.GetAsync("/api/v1/showcase")).ReadJsonAsync();
        return [.. body.Data().GetProperty("items").EnumerateArray().Select(i => i.GetProperty("storeName").GetString())];
    }

    private static async Task AssertNoDailyPickAsync(HttpClient shopper)
    {
        using var pick = await (await shopper.GetAsync("/api/v1/daily-pick")).ReadJsonAsync();
        pick.Data().GetProperty("product").ValueKind.ShouldBe(JsonValueKind.Null);
        pick.Data().GetProperty("availableUntil").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private async Task SetDailyPickAsync(string slug, Guid tenantId, Guid productId, int cutoffHour)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(new ResolvedTenant(new TenantId(tenantId), slug, TenantStatus.Active, TenantPlan.Free));
        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new SetDailyPickCommand(productId, cutoffHour));
        result.IsSuccess.ShouldBeTrue();
    }

    private async Task<(string Slug, HttpClient Admin)> AdminAsync()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        return (slug, factory.ForStore(slug, await factory.LoginStaffAsync(slug, email)));
    }

    private async Task<(string Slug, Guid TenantId, HttpClient Admin)> AdminWithIdAsync()
    {
        var (slug, email, tenantId) = await factory.SignupStoreWithIdAsync();
        return (slug, tenantId, factory.ForStore(slug, await factory.LoginStaffAsync(slug, email)));
    }

    private async Task<HttpClient> SuperAdminAsync()
    {
        var (slug, _) = await factory.SignupStoreAsync();
        var email = $"suporte@{slug}.com.br";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Slug == TenantSlug.FromPersistence(slug));
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(new ResolvedTenant(tenant.Id, slug, tenant.Status, TenantPlan.Free));
            var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(TestApi.StrongPassword);
            db.StaffUsers.Add(StaffUser.Create(tenant.Id, "Suporte", SharedKernel.Email.Create(email).Value, hash, Roles.SuperAdmin, DateTimeOffset.UtcNow).Value);
            await db.SaveChangesAsync();
        }

        return factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
    }

    private static object CampaignBody(string name, bool published, int startsInDays = -1, int endsInDays = 5, string? accentColor = null, IEnumerable<string>? productIds = null) => new
    {
        name,
        published,
        startsAt = DateTimeOffset.UtcNow.AddDays(startsInDays).ToString("O"),
        endsAt = DateTimeOffset.UtcNow.AddDays(endsInDays).ToString("O"),
        heroTitle = "Presenteie com flores",
        accentColor,
        productIds,
    };

    private static async Task<JsonElement> CreateCampaignAsync(
        HttpClient admin, string name, bool published, int startsInDays = -1, int endsInDays = 5, IEnumerable<string>? productIds = null)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/campaigns", CampaignBody(name, published, startsInDays, endsInDays, productIds: productIds));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("campaign").Clone();
    }

    private static async Task<JsonElement> CreatePickupAsync(HttpClient admin, string name, bool isActive)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/pickup-points", new
        {
            name,
            street = "Avenida Paulista",
            number = "1000",
            neighborhood = "Bela Vista",
            city = "São Paulo",
            state = "SP",
            zipCode = "01310-100",
            isActive,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("pickupPoint").Clone();
    }

    private static async Task<string> ProductAsync(HttpClient admin, int stock, bool isActive = true)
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
            isActive,
            isFeatured = false,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("product").GetProperty("id").GetString()!;
    }

    private static async Task<(string OrderId, string Token)> OrderAsync(HttpClient shopper, string productId, string phone = "(11) 99999-0000")
    {
        var response = await shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Cliente Teste",
            customerPhone = phone,
            customerEmail = "cliente@teste.com.br",
            items = new[] { new { productId, quantity = 1 } },
            deliveryMethod = "retirada",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var order = body.Data().GetProperty("order");
        return (order.GetProperty("id").GetString()!, order.GetProperty("accessToken").GetString()!);
    }

    private static async Task DeliverAsync(HttpClient admin, string orderId)
    {
        var response = await admin.PatchAsJsonAsync($"/api/v1/orders/{orderId}/status", new { status = "entregue" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/v1/daily-pick")]
    [InlineData("/api/v1/reviews/featured")]
    public async Task Store_route_without_a_resolved_store_is_a_client_error_not_a_500(string path)
    {
        // Host desconhecido: nenhuma loja no contexto. Antes virava 500 ("exceção não tratada").
        var stranger = factory.ForStore("loja-que-nao-existe-" + Guid.NewGuid().ToString("N")[..8]);

        using var response = await stranger.GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var body = await response.ReadJsonAsync();
        body.RootElement.GetProperty("error").GetProperty("code").GetString().ShouldBe("AUTHENTICATION_REQUIRED");
    }

    private static object Review(string productId, string orderId, string token, int rating = 5, string? text = null, string? occasion = null) =>
        new { productId, orderId, accessToken = token, rating, text, occasion };
}
