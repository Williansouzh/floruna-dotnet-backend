using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>Loja nova por teste, com equipe logada e atalhos de catálogo/checkout (isolamento por loja).</summary>
public sealed record StoreKit(FlorunaApiFactory Factory, string Slug, string Email, Guid TenantId, string AdminToken)
{
    public HttpClient Admin => Factory.ForStore(Slug, AdminToken);

    public HttpClient Shopper => Factory.ForStore(Slug);

    public static async Task<StoreKit> CreateAsync(FlorunaApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var (slug, email, tenantId) = await factory.SignupStoreWithIdAsync();
        return new StoreKit(factory, slug, email, tenantId, await factory.LoginStaffAsync(slug, email));
    }

    public async Task<string> ProductAsync(int stock = 10, long price = 10_000)
    {
        var response = await Admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price,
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

    /// <summary>Produto com a tributação completa (o que a emissão fiscal exige), preenchida por um PUT parcial.</summary>
    public async Task<string> TaxedProductAsync(int stock = 10, long price = 10_000)
    {
        var id = await ProductAsync(stock, price);
        var taxed = await Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { ncm = "06031900", origem = "0", cfop = "5102", csosn = "102", unidade = "un" });
        taxed.StatusCode.ShouldBe(HttpStatusCode.OK, await taxed.Content.ReadAsStringAsync());
        return id;
    }

    /// <summary>Faz um pedido retirada na loja; devolve (id, token público).</summary>
    public async Task<(string Id, string Token)> PlaceAsync(string productId, int quantity = 1, string name = "Maria Compradora")
    {
        var response = await Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = name,
            customerPhone = "11999990000",
            customerEmail = "maria@example.com",
            items = new[] { new { productId, quantity } },
            deliveryMethod = "retirada",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var order = body.Data().GetProperty("order");
        return (order.GetProperty("id").GetString()!, order.GetProperty("accessToken").GetString()!);
    }

    public async Task<JsonDocument> GetJsonAsync(string path, HttpClient? client = null) =>
        await (await (client ?? Admin).GetAsync(path)).ReadJsonAsync();
}
