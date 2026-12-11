using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Modelos de cartão: cadastro nas configurações, escolha no checkout e cópia congelada no pedido.</summary>
[Collection(ApiCollection.Name)]
public sealed class GiftCardTemplateTests(FlorunaApiFactory factory)
{
    private static readonly string DeliveryDay = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static object Template(string id, string name = "Rosas brancas", bool active = true) => new
    {
        id,
        name,
        frontImage = "/cartoes/redoute-rosas-brancas.jpg",
        backImage = "",
        finish = "handwritten",
        textBox = new { x = 12.5, y = 16, w = 76, h = 70 },
        inkColor = "#26304F",
        widthMm = 100,
        heightMm = 140,
        active,
    };

    [Fact]
    public async Task Templates_are_saved_normalized_and_reach_the_public_settings()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        var saved = await owner.PutAsJsonAsync("/api/v1/settings", new { giftCardTemplates = new[] { Template("rosas") } });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using var body = await (await factory.ForStore(slug).GetAsync("/api/v1/settings")).ReadJsonAsync();
        var template = body.Data().GetProperty("settings").GetProperty("giftCardTemplates")[0];
        template.GetProperty("id").GetString().ShouldBe("rosas");
        template.GetProperty("inkColor").GetString().ShouldBe("#26304f");
        template.GetProperty("textBox").GetProperty("x").GetDecimal().ShouldBe(12.5m);
        template.GetProperty("active").GetBoolean().ShouldBeTrue();

        var duplicated = await owner.PutAsJsonAsync("/api/v1/settings", new { giftCardTemplates = new[] { Template("rosas"), Template("rosas") } });
        duplicated.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Checkout_charges_the_card_and_freezes_the_chosen_template_in_the_order()
    {
        var (slug, owner, product) = await StoreWithProductAsync();
        await owner.PutAsJsonAsync("/api/v1/settings", new { giftCardPrice = 700, giftCardTemplates = new[] { Template("rosas") } });

        var response = await factory.ForStore(slug).PostAsJsonAsync("/api/v1/orders", Checkout(product, "rosas"));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var placed = await response.ReadJsonAsync();
        var order = placed.Data().GetProperty("order");
        order.GetProperty("giftCardFee").GetInt64().ShouldBe(700);
        order.GetProperty("total").GetInt64().ShouldBe(10_700);

        // A loja renomeia o modelo depois: o pedido continua com o que o cliente viu (lido de volta do banco).
        await owner.PutAsJsonAsync("/api/v1/settings", new { giftCardTemplates = new[] { Template("rosas", name: "Outro nome") } });
        var id = order.GetProperty("id").GetString();
        var token = order.GetProperty("accessToken").GetString();
        using var stored = await (await factory.ForStore(slug).GetAsync($"/api/v1/orders/{id}?token={token}")).ReadJsonAsync();
        var copy = stored.Data().GetProperty("order").GetProperty("giftCard").GetProperty("template");
        copy.GetProperty("name").GetString().ShouldBe("Rosas brancas");
        copy.GetProperty("finish").GetString().ShouldBe("handwritten");
        copy.GetProperty("textBox").GetProperty("x").GetDecimal().ShouldBe(12.5m);
        copy.GetProperty("widthMm").GetDecimal().ShouldBe(100m);
        copy.TryGetProperty("active", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_disabled_or_unknown_template_is_refused_and_no_template_keeps_the_text_only_card()
    {
        var (slug, owner, product) = await StoreWithProductAsync();
        await owner.PutAsJsonAsync("/api/v1/settings", new { giftCardTemplates = new[] { Template("rosas", active: false) } });
        var shopper = factory.ForStore(slug);

        var disabled = await shopper.PostAsJsonAsync("/api/v1/orders", Checkout(product, "rosas"));
        disabled.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await disabled.Content.ReadAsStringAsync()).ShouldContain("não está mais disponível");
        (await shopper.PostAsJsonAsync("/api/v1/orders", Checkout(product, "nao-existe"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var textOnly = await shopper.PostAsJsonAsync("/api/v1/orders", Checkout(product, null));
        textOnly.StatusCode.ShouldBe(HttpStatusCode.Created, await textOnly.Content.ReadAsStringAsync());
        using var body = await textOnly.ReadJsonAsync();
        var order = body.Data().GetProperty("order");
        order.GetProperty("giftCardFee").GetInt64().ShouldBe(590); // preço padrão da loja
        order.GetProperty("giftCard").GetProperty("template").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    private async Task<(string Slug, HttpClient Owner, string Product)> StoreWithProductAsync()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        var response = await owner.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 10_000,
            cost = 4_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 10,
            isActive = true,
            isFeatured = false,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        return (slug, owner, body.Data().GetProperty("product").GetProperty("id").GetString()!);
    }

    private static object Checkout(string productId, string? templateId) => new
    {
        customerName = "Cliente Teste",
        customerPhone = "(11) 99999-0000",
        customerEmail = "cliente@teste.com.br",
        items = new[] { new { productId, quantity = 1 } },
        deliveryMethod = "entrega",
        address = new { recipientName = "Mãe", street = "Rua das Flores", number = "10", neighborhood = "Centro", city = "São Paulo", state = "SP", zipCode = "01310-100" },
        deliveryDate = DeliveryDay,
        deliveryTimeWindow = "tarde",
        giftCard = new { message = "Feliz aniversário!", to = "Ana", from = "Pedro", templateId },
    };
}
