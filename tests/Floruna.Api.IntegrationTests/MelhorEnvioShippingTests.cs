using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Shipping;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Frete nacional, Fase 1b: conexão OAuth por loja, cotação com cache e contingência. O Melhor Envio é falso.</summary>
[Collection(ApiCollection.Name)]
public sealed class MelhorEnvioShippingTests(FlorunaApiFactory factory)
{
    /// <summary>Uma instância da classe por teste: o Melhor Envio falso nasce zerado em CADA teste (ele é compartilhado entre as classes).</summary>
    private readonly FakeMelhorEnvioClient _fake = ResetFake(factory);

    private FakeMelhorEnvioClient Fake => _fake;

    private static FakeMelhorEnvioClient ResetFake(FlorunaApiFactory factory)
    {
        var fake = factory.Services.GetRequiredService<FakeMelhorEnvioClient>();
        fake.Reset();
        return fake;
    }

    private static object Settings(bool enabled = true, string fallbackMode = "flat_rate", int productionDays = 2, string[]? services = null, string localZonePriority = "both") => new
    {
        enabled,
        originZip = "01001-000",
        senderName = "Flor de Lírios",
        senderEmail = "oi@flordelirios.test",
        senderPhone = "(11) 99999-0000",
        senderDocument = "11.222.333/0001-81",
        street = "Rua das Flores",
        number = "100",
        neighborhood = "Centro",
        city = "São Paulo",
        state = "SP",
        extraProductionDays = productionDays,
        defaultPackage = new { weightGrams = 500, heightCm = 10, widthCm = 20, lengthCm = 20 },
        enabledServices = services ?? [],
        fallbackMode,
        fallbackMessage = "Combinamos o frete pelo WhatsApp.",
        localZonePriority,
    };

    /// <summary>Navegador do lojista no retorno do OAuth: sem cabeçalho de loja e sem seguir redirecionamento.</summary>
    private HttpClient Browser() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string StateFrom(string authorizeUrl) => Uri.UnescapeDataString(authorizeUrl[(authorizeUrl.IndexOf("state=", StringComparison.Ordinal) + 6)..]);

    private async Task<string> StartAsync(StoreKit store)
    {
        var started = await store.Admin.PostAsync("/api/v1/shipping/connection/start", null);
        started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        using var body = await started.ReadJsonAsync();
        return body.Data().GetProperty("authorizeUrl").GetString()!;
    }

    private async Task<StoreKit> ConnectedStoreAsync(string fallbackMode = "flat_rate", int productionDays = 2, string[]? services = null, TenantPlan plan = TenantPlan.Pro, string localZonePriority = "both")
    {
        var store = await factory.CreateStoreOnPlanAsync(plan);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(fallbackMode: fallbackMode, productionDays: productionDays, services: services, localZonePriority: localZonePriority))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var callback = await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=abc&state={Uri.EscapeDataString(StateFrom(await StartAsync(store)))}");
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return store;
    }

    private static async Task<string> ProductWithPackageAsync(StoreKit store, int weight = 500, int height = 10, int width = 20, int length = 20, long price = 10_000)
    {
        var id = await store.ProductAsync(price: price);
        (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = weight, heightCm = height, widthCm = width, lengthCm = length })).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    private static async Task<JsonDocument> QuoteAsync(HttpClient shopper, string zip, params (string ProductId, int Quantity)[] items)
    {
        var response = await shopper.PostAsJsonAsync("/api/v1/shipping/quote", new { zipCode = zip, items = items.Select(i => new { productId = i.ProductId, quantity = i.Quantity }) });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadJsonAsync();
    }

    // ---- conexão ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(TenantPlan.Free)]
    [InlineData(TenantPlan.Essential)]
    public async Task Lower_plans_cannot_manage_the_connection(TenantPlan plan)
    {
        var store = await factory.CreateStoreOnPlanAsync(plan);

        (await store.Admin.GetAsync("/api/v1/shipping/connection")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await store.Admin.PostAsync("/api/v1/shipping/connection/start", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await store.Admin.DeleteAsync("/api/v1/shipping/connection")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Start_returns_the_authorize_url_with_a_signed_state_and_a_store_that_never_connected_shows_not_connected()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        using (var before = await (await store.Admin.GetAsync("/api/v1/shipping/connection")).ReadJsonAsync())
        {
            before.Data().GetProperty("connected").GetBoolean().ShouldBeFalse();
            before.Data().GetProperty("configured").GetBoolean().ShouldBeTrue();
            before.Data().GetProperty("status").GetString().ShouldBe("not_connected");
        }

        var url = await StartAsync(store);

        url.ShouldContain("client_id=test-client");
        StateFrom(url).Length.ShouldBeGreaterThan(20);
    }

    [Fact]
    public async Task Callback_connects_the_store_of_the_state_stores_tokens_encrypted_and_redirects_back_to_the_store()
    {
        var fake = Fake;
        fake.OnExchange = _ => fake.NewTokens();
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var state = StateFrom(await StartAsync(store));

        var callback = await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=the-code&state={Uri.EscapeDataString(state)}");

        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var location = callback.Headers.Location!.ToString();
        location.ShouldStartWith($"https://{store.Slug}.");
        location.ShouldEndWith("melhorenvio=connected");
        fake.Exchanges.ShouldBe(["the-code"]);

        var read = await store.Admin.GetAsync("/api/v1/shipping/connection");
        var text = await read.Content.ReadAsStringAsync();
        text.ShouldNotContain("access-");
        text.ShouldNotContain("refresh-");
        using (var body = JsonDocument.Parse(text))
        {
            body.Data().GetProperty("connected").GetBoolean().ShouldBeTrue();
            body.Data().GetProperty("status").GetString().ShouldBe("connected");
            body.Data().GetProperty("accessExpiresAt").GetString().ShouldNotBeNullOrEmpty();
        }

        await store.SeedAsync(async (db, _) =>
        {
            var connection = await db.ShippingConnections.SingleAsync(c => c.TenantId == new TenantId(store.TenantId));
            connection.AccessTokenEncrypted.ShouldNotBeNullOrEmpty();
            connection.AccessTokenEncrypted.ShouldNotContain("access-");
            connection.RefreshTokenEncrypted.ShouldNotContain("refresh-");
        });
    }

    [Fact]
    public async Task Callback_with_a_forged_state_or_an_authorization_error_changes_nothing()
    {
        var fake = Fake;
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var good = StateFrom(await StartAsync(store));

        var forged = await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=x&state={Uri.EscapeDataString(good[..^4] + "AAAA")}");
        var garbage = await Browser().GetAsync("/api/v1/shipping/oauth/callback?code=x&state=nada");
        var missing = await Browser().GetAsync("/api/v1/shipping/oauth/callback?code=x");
        var denied = await Browser().GetAsync($"/api/v1/shipping/oauth/callback?error=access_denied&state={Uri.EscapeDataString(good)}");

        foreach (var response in new[] { forged, garbage, missing })
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            response.Headers.Location!.ToString().ShouldEndWith("melhorenvio=error");
            response.Headers.Location.ToString().ShouldNotContain(store.Slug);
        }

        denied.Headers.Location!.ToString().ShouldStartWith($"https://{store.Slug}.");
        denied.Headers.Location.ToString().ShouldEndWith("melhorenvio=error");
        fake.Exchanges.ShouldBeEmpty();
        using var body = await (await store.Admin.GetAsync("/api/v1/shipping/connection")).ReadJsonAsync();
        body.Data().GetProperty("connected").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Callback_when_the_exchange_fails_redirects_with_error_and_does_not_connect()
    {
        var fake = Fake;
        fake.OnExchange = _ => Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "recusado");
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        var callback = await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=x&state={Uri.EscapeDataString(StateFrom(await StartAsync(store)))}");

        callback.Headers.Location!.ToString().ShouldEndWith("melhorenvio=error");
        using var body = await (await store.Admin.GetAsync("/api/v1/shipping/connection")).ReadJsonAsync();
        body.Data().GetProperty("connected").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Disconnect_removes_the_tokens_and_the_store_can_connect_again()
    {
        var store = await ConnectedStoreAsync();

        (await store.Admin.DeleteAsync("/api/v1/shipping/connection")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using (var body = await (await store.Admin.GetAsync("/api/v1/shipping/connection")).ReadJsonAsync())
        {
            body.Data().GetProperty("connected").GetBoolean().ShouldBeFalse();
        }

        (await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=again&state={Uri.EscapeDataString(StateFrom(await StartAsync(store)))}")).Headers.Location!.ToString().ShouldEndWith("connected");
    }

    // ---- cotação ----------------------------------------------------------------------------------

    [Fact]
    public async Task Quote_lists_the_available_services_cheapest_first_with_production_days_added_and_skips_the_ones_that_cannot_serve()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync(productionDays: 2);
        var product = await ProductWithPackageAsync(store, price: 12_000);

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 2));

        var data = body.Data();
        data.GetProperty("available").GetBoolean().ShouldBeTrue();
        data.GetProperty("fallback").ValueKind.ShouldBe(JsonValueKind.Null);
        var options = data.GetProperty("options").EnumerateArray().ToList();
        options.Select(o => o.GetProperty("name").GetString()).ShouldBe([".Package", "PAC", "SEDEX"]);
        options[0].GetProperty("price").GetInt64().ShouldBe(2_100);
        options[0].GetProperty("carrierDays").GetInt32().ShouldBe(6);
        options[0].GetProperty("estimatedDays").GetInt32().ShouldBe(8);
        options[0].GetProperty("label").GetString().ShouldBe("Entrega estimada em até 8 dias úteis");
        options[2].GetProperty("estimatedDays").GetInt32().ShouldBe(5);
        options[1].GetProperty("serviceId").GetString().ShouldBe("1");

        // O carrinho vira UMA embalagem (peso soma, altura empilha) e o seguro é o valor dos produtos, limitado a R$ 100 em envio não comercial.
        var call = fake.Calculations.ShouldHaveSingleItem();
        call.FromZip.ShouldBe("01001000");
        call.ToZip.ShouldBe("20040020");
        call.Package.ShouldBe(new Floruna.Domain.Shipping.ShippingPackage(1_000, 20, 20, 20));
        call.InsuranceCents.ShouldBe(10_000); // envio não comercial: o seguro declarado é limitado a R$ 100
        fake.CalculateTokens.ShouldHaveSingleItem().ShouldStartWith("access-");
    }

    [Fact]
    public async Task Quote_offers_only_the_services_the_store_enabled()
    {
        var store = await ConnectedStoreAsync(services: ["1", "3"]);
        var product = await ProductWithPackageAsync(store);

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        body.Data().GetProperty("options").EnumerateArray().Select(o => o.GetProperty("serviceId").GetString()).ToList().ShouldBe(["3", "1"]);
    }

    [Fact]
    public async Task Quote_uses_the_store_default_package_for_a_product_without_measures()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync();
        var bare = await store.ProductAsync();

        using var body = await QuoteAsync(store.Shopper, "20040-020", (bare, 1));

        body.Data().GetProperty("available").GetBoolean().ShouldBeTrue();
        fake.Calculations.ShouldHaveSingleItem().Package.ShouldBe(new Floruna.Domain.Shipping.ShippingPackage(500, 10, 20, 20));
    }

    [Fact]
    public async Task Same_quote_is_served_from_cache_but_a_different_zip_or_another_store_calls_the_service()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);

        (await QuoteAsync(store.Shopper, "20040-020", (product, 1))).Dispose();
        (await QuoteAsync(store.Shopper, "20040-020", (product, 1))).Dispose();
        fake.Calculations.Count.ShouldBe(1);

        (await QuoteAsync(store.Shopper, "30140-071", (product, 1))).Dispose();
        fake.Calculations.Count.ShouldBe(2);

        // A conta de cada loja tem preço próprio: o cache nunca atravessa lojas, mesmo com a mesma origem e embalagem.
        var other = await ConnectedStoreAsync();
        var otherProduct = await ProductWithPackageAsync(other);
        (await QuoteAsync(other.Shopper, "20040-020", (otherProduct, 1))).Dispose();
        fake.Calculations.Count.ShouldBe(3);
    }

    [Fact]
    public async Task When_the_service_fails_the_checkout_gets_the_flat_rate_fallback_and_never_an_error()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync(fallbackMode: "flat_rate");
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1_500 })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var product = await ProductWithPackageAsync(store);
        fake.OnCalculate = (_, _) => Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "fora do ar");

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        var data = body.Data();
        data.GetProperty("available").GetBoolean().ShouldBeTrue();
        data.GetProperty("options").GetArrayLength().ShouldBe(0);
        data.GetProperty("reason").GetString().ShouldBe("unavailable");
        data.GetProperty("fallback").GetProperty("mode").GetString().ShouldBe("flat_rate");
        data.GetProperty("fallback").GetProperty("fee").GetInt64().ShouldBe(1_500);
    }

    [Fact]
    public async Task When_the_service_fails_in_message_mode_nothing_is_charged_and_the_message_is_shown()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync(fallbackMode: "message");
        var product = await ProductWithPackageAsync(store);
        fake.OnCalculate = (_, _) => Error.Upstream("MELHOR_ENVIO_ERROR", "500");

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        var fallback = body.Data().GetProperty("fallback");
        fallback.GetProperty("mode").GetString().ShouldBe("message");
        fallback.GetProperty("fee").GetInt64().ShouldBe(0);
        fallback.GetProperty("message").GetString().ShouldBe("Combinamos o frete pelo WhatsApp.");
    }

    [Fact]
    public async Task A_failed_quote_is_not_cached()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);
        fake.OnCalculate = (_, _) => Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "fora do ar");
        (await QuoteAsync(store.Shopper, "20040-020", (product, 1))).Dispose();

        fake.OnCalculate = (_, _) => Result.Success(FakeMelhorEnvioClient.DefaultRates);
        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        body.Data().GetProperty("options").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task A_rejected_token_is_refreshed_once_and_the_quote_is_retried_with_the_new_token()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);
        var first = true;
        fake.OnCalculate = (token, _) =>
        {
            if (first)
            {
                first = false;
                return Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "token recusado");
            }

            return Result.Success(FakeMelhorEnvioClient.DefaultRates);
        };

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        body.Data().GetProperty("options").GetArrayLength().ShouldBe(3);
        fake.Refreshes.Count.ShouldBe(1);
        fake.CalculateTokens.Count.ShouldBe(2);
        fake.CalculateTokens[1].ShouldNotBe(fake.CalculateTokens[0]);
    }

    [Fact]
    public async Task When_the_refresh_is_refused_the_store_needs_to_authorize_again_and_only_local_delivery_is_offered_meanwhile()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);
        fake.OnCalculate = (_, _) => Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "token recusado");
        fake.OnRefresh = _ => Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "revogado");

        using (var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1)))
        {
            body.Data().GetProperty("available").GetBoolean().ShouldBeFalse();
            body.Data().GetProperty("reason").GetString().ShouldBe("not_connected");
        }

        using var connection = await (await store.Admin.GetAsync("/api/v1/shipping/connection")).ReadJsonAsync();
        connection.Data().GetProperty("connected").GetBoolean().ShouldBeFalse();
        connection.Data().GetProperty("status").GetString().ShouldBe("needs_reauth");

        // Sem token não se tenta de novo: o próximo comprador nem dispara chamada ao serviço.
        var callsBefore = fake.Calculations.Count;
        using var next = await QuoteAsync(store.Shopper, "30140-071", (product, 1));
        next.Data().GetProperty("available").GetBoolean().ShouldBeFalse();
        fake.Calculations.Count.ShouldBe(callsBefore);
    }

    [Fact]
    public async Task A_token_close_to_expiring_is_renewed_before_the_quote()
    {
        var fake = Fake;
        MelhorEnvioTokens? exchanged = null;
        fake.OnExchange = _ => exchanged = fake.NewTokens(TimeSpan.FromHours(12));
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        body.Data().GetProperty("options").GetArrayLength().ShouldBe(3);
        fake.Refreshes.Count.ShouldBe(1);
        fake.Refreshes.ShouldHaveSingleItem().ShouldBe(exchanged!.RefreshToken);
        fake.CalculateTokens.ShouldHaveSingleItem().ShouldNotBe(exchanged.AccessToken);
    }

    [Fact]
    public async Task Quote_says_unavailable_when_the_store_does_not_offer_national_shipping()
    {
        var free = await factory.CreateStoreOnPlanAsync(TenantPlan.Free);
        var freeProduct = await free.ProductAsync();
        var pro = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var proProduct = await pro.ProductAsync();
        var disabled = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        (await disabled.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(enabled: false))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var disabledProduct = await disabled.ProductAsync();
        var notConnected = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        (await notConnected.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings())).StatusCode.ShouldBe(HttpStatusCode.OK);
        var notConnectedProduct = await notConnected.ProductAsync();

        using var onFree = await QuoteAsync(free.Shopper, "20040-020", (freeProduct, 1));
        using var onUnconfigured = await QuoteAsync(pro.Shopper, "20040-020", (proProduct, 1));
        using var onDisabled = await QuoteAsync(disabled.Shopper, "20040-020", (disabledProduct, 1));
        using var onNotConnected = await QuoteAsync(notConnected.Shopper, "20040-020", (notConnectedProduct, 1));

        (onFree.Data().GetProperty("available").GetBoolean(), onFree.Data().GetProperty("reason").GetString()).ShouldBe((false, "plan_not_allowed"));
        (onUnconfigured.Data().GetProperty("available").GetBoolean(), onUnconfigured.Data().GetProperty("reason").GetString()).ShouldBe((false, "not_enabled"));
        (onDisabled.Data().GetProperty("available").GetBoolean(), onDisabled.Data().GetProperty("reason").GetString()).ShouldBe((false, "not_enabled"));
        (onNotConnected.Data().GetProperty("available").GetBoolean(), onNotConnected.Data().GetProperty("reason").GetString()).ShouldBe((false, "not_connected"));
    }

    [Fact]
    public async Task Quote_validates_the_zip_and_the_items()
    {
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);
        var other = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var foreign = await other.ProductAsync();

        async Task<HttpStatusCode> Post(object body) => (await store.Shopper.PostAsJsonAsync("/api/v1/shipping/quote", body)).StatusCode;

        (await Post(new { zipCode = "123", items = new[] { new { productId = product, quantity = 1 } } })).ShouldBe(HttpStatusCode.BadRequest);
        (await Post(new { zipCode = "20040-020", items = Array.Empty<object>() })).ShouldBe(HttpStatusCode.BadRequest);
        (await Post(new { zipCode = "20040-020", items = new[] { new { productId = product, quantity = 0 } } })).ShouldBe(HttpStatusCode.BadRequest);
        (await Post(new { zipCode = "20040-020", items = new[] { new { productId = Guid.NewGuid().ToString(), quantity = 1 } } })).ShouldBe(HttpStatusCode.BadRequest);
        // Produto de outra loja não existe para esta.
        (await Post(new { zipCode = "20040-020", items = new[] { new { productId = foreign, quantity = 1 } } })).ShouldBe(HttpStatusCode.BadRequest);
    }

    // ---- checkout (Fase 1c) -----------------------------------------------------------------------

    private const string ValidCpf = "529.982.247-25";

    private static object Order(string productId, object? shipping, string zip = "20040-020", string deliveryMethod = "entrega", int quantity = 1) => new
    {
        idempotencyKey = Guid.NewGuid().ToString(),
        customerName = "Maria Compradora",
        customerPhone = "11999990000",
        customerEmail = "maria@example.com",
        items = new[] { new { productId, quantity } },
        deliveryMethod,
        address = new
        {
            recipientName = "Maria Compradora",
            street = "Rua Sete de Setembro",
            number = "10",
            complement = string.Empty,
            neighborhood = "Centro",
            city = "Rio de Janeiro",
            state = "RJ",
            zipCode = zip,
            deliveryNotes = string.Empty,
        },
        shipping,
    };

    private static async Task<(HttpStatusCode Status, JsonDocument Body)> PlaceAsync(StoreKit store, object order)
    {
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", order);
        return (response.StatusCode, await response.ReadJsonAsync());
    }

    [Fact]
    public async Task Checkout_with_a_national_option_recotes_on_the_server_charges_the_quoted_fee_and_freezes_the_choice_in_the_order()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync(productionDays: 2);
        var product = await ProductWithPackageAsync(store, price: 12_000);
        (await QuoteAsync(store.Shopper, "20040-020", (product, 1))).Dispose();

        var (status, body) = await PlaceAsync(store, Order(product, new { serviceId = "1", document = ValidCpf }));

        using (body)
        {
            status.ShouldBe(HttpStatusCode.Created, body.RootElement.ToString());
            var order = body.Data().GetProperty("order");
            order.GetProperty("deliveryFee").GetInt64().ShouldBe(2_450);
            order.GetProperty("total").GetInt64().ShouldBe(12_000 + 2_450);
            order.GetProperty("deliveryDate").ValueKind.ShouldBe(JsonValueKind.Null);
            var shipping = order.GetProperty("shipping");
            shipping.GetProperty("provider").GetString().ShouldBe("melhor_envio");
            shipping.GetProperty("serviceId").GetString().ShouldBe("1");
            shipping.GetProperty("serviceName").GetString().ShouldBe("PAC");
            shipping.GetProperty("carrier").GetString().ShouldBe("Correios");
            shipping.GetProperty("price").GetInt64().ShouldBe(2_450);
            shipping.GetProperty("estimatedDays").GetInt32().ShouldBe(10);
            shipping.GetProperty("label").GetString().ShouldBe("Melhor Envio · PAC");
            // O CPF é dado pessoal: a resposta ao comprador não o devolve.
            shipping.TryGetProperty("recipientDocument", out _).ShouldBeFalse();

            // A equipe vê o documento (a etiqueta da Fase 2 precisa dele) e o selo do tipo de entrega.
            using var internalView = await (await store.Admin.GetAsync($"/api/v1/orders/{order.GetProperty("id").GetString()}")).ReadJsonAsync();
            var staffShipping = internalView.Data().GetProperty("order").GetProperty("shipping");
            staffShipping.GetProperty("recipientDocument").GetString().ShouldBe("52998224725");
            staffShipping.GetProperty("label").GetString().ShouldBe("Melhor Envio · PAC");
        }

        // A recotação veio do cache da cotação anterior: o checkout não dobra as chamadas ao serviço.
        fake.Calculations.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Checkout_ignores_a_price_sent_by_the_client_and_refuses_an_option_the_quote_no_longer_offers()
    {
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);

        var (cheat, cheatBody) = await PlaceAsync(store, Order(product, new { serviceId = "1", document = ValidCpf, price = 1, fee = 1 }));
        using (cheatBody)
        {
            cheat.ShouldBe(HttpStatusCode.Created);
            cheatBody.Data().GetProperty("order").GetProperty("deliveryFee").GetInt64().ShouldBe(2_450);
        }

        var (gone, goneBody) = await PlaceAsync(store, Order(product, new { serviceId = "99", document = ValidCpf }));
        using (goneBody)
        {
            gone.ShouldBe(HttpStatusCode.Conflict);
            goneBody.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_OPTION_CHANGED");
        }

        // Serviço que o Melhor Envio marcou como indisponível para o trecho também não pode ser escolhido.
        var (unavailable, unavailableBody) = await PlaceAsync(store, Order(product, new { serviceId = "4", document = ValidCpf }));
        using (unavailableBody)
        {
            unavailable.ShouldBe(HttpStatusCode.Conflict);
        }
    }

    [Fact]
    public async Task Checkout_requires_a_valid_recipient_document_for_a_carrier_option_and_a_delivery_not_pickup()
    {
        var store = await ConnectedStoreAsync();
        var product = await ProductWithPackageAsync(store);

        foreach (var shipping in new object?[] { new { serviceId = "1" }, new { serviceId = "1", document = "111.111.111-11" }, new { serviceId = "1", document = "123" }, new { serviceId = string.Empty, document = ValidCpf } })
        {
            var (status, body) = await PlaceAsync(store, Order(product, shipping));
            using (body)
            {
                status.ShouldBe(HttpStatusCode.BadRequest, shipping!.ToString());
            }
        }

        var (pickup, pickupBody) = await PlaceAsync(store, Order(product, new { serviceId = "1", document = ValidCpf }, deliveryMethod: "retirada"));
        using (pickupBody)
        {
            pickup.ShouldBe(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Checkout_can_pick_the_fallback_only_when_the_service_is_down_and_it_charges_the_store_flat_rate()
    {
        var fake = Fake;
        var store = await ConnectedStoreAsync(fallbackMode: "flat_rate");
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1_500 })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var product = await ProductWithPackageAsync(store);

        // Serviço saudável: a contingência não está disponível, então escolhê-la é recusado.
        var (healthy, healthyBody) = await PlaceAsync(store, Order(product, new { serviceId = "fallback" }));
        using (healthyBody)
        {
            healthy.ShouldBe(HttpStatusCode.Conflict);
            healthyBody.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_OPTION_CHANGED");
        }

        // CEP diferente: a cotação saudável de cima ficou em cache e mascararia a queda.
        fake.OnCalculate = (_, _) => Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "fora do ar");
        var (status, body) = await PlaceAsync(store, Order(product, new { serviceId = "fallback" }, zip: "30140-071"));
        using (body)
        {
            status.ShouldBe(HttpStatusCode.Created, body.RootElement.ToString());
            var order = body.Data().GetProperty("order");
            order.GetProperty("deliveryFee").GetInt64().ShouldBe(1_500);
            order.GetProperty("shipping").GetProperty("provider").GetString().ShouldBe("fallback");
            order.GetProperty("shipping").GetProperty("label").GetString().ShouldBe("Frete a combinar");
        }
    }

    [Fact]
    public async Task Checkout_with_national_shipping_is_refused_when_the_store_does_not_offer_it()
    {
        var free = await factory.CreateStoreOnPlanAsync(TenantPlan.Free);
        var freeProduct = await free.ProductAsync();
        var notConnected = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        (await notConnected.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings())).StatusCode.ShouldBe(HttpStatusCode.OK);
        var notConnectedProduct = await notConnected.ProductAsync();

        foreach (var (store, product) in new[] { (free, freeProduct), (notConnected, notConnectedProduct) })
        {
            var (status, body) = await PlaceAsync(store, Order(product, new { serviceId = "1", document = ValidCpf }));
            using (body)
            {
                status.ShouldBe(HttpStatusCode.Conflict);
                body.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_UNAVAILABLE");
            }
        }
    }

    [Fact]
    public async Task A_local_zone_reserved_for_local_delivery_gets_no_national_shipping_but_other_zips_still_do()
    {
        var store = await ConnectedStoreAsync(localZonePriority: "local_only");
        (await store.Admin.PostAsJsonAsync("/api/v1/delivery-zones", new { name = "Centro RJ", zipStart = "20000-000", zipEnd = "20999-999", fee = 1_000 })).IsSuccessStatusCode.ShouldBeTrue();
        var product = await ProductWithPackageAsync(store);

        using (var inside = await QuoteAsync(store.Shopper, "20040-020", (product, 1)))
        {
            inside.Data().GetProperty("available").GetBoolean().ShouldBeFalse();
            inside.Data().GetProperty("reason").GetString().ShouldBe("local_zone_only");
        }

        var (status, body) = await PlaceAsync(store, Order(product, new { serviceId = "1", document = ValidCpf }));
        using (body)
        {
            status.ShouldBe(HttpStatusCode.Conflict);
        }

        using var outside = await QuoteAsync(store.Shopper, "30140-071", (product, 1));
        outside.Data().GetProperty("available").GetBoolean().ShouldBeTrue();
        outside.Data().GetProperty("options").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task With_priority_both_a_local_zone_keeps_offering_the_national_options_too()
    {
        var store = await ConnectedStoreAsync(localZonePriority: "both");
        (await store.Admin.PostAsJsonAsync("/api/v1/delivery-zones", new { name = "Centro RJ", zipStart = "20000-000", zipEnd = "20999-999", fee = 1_000 })).IsSuccessStatusCode.ShouldBeTrue();
        var product = await ProductWithPackageAsync(store);

        using var body = await QuoteAsync(store.Shopper, "20040-020", (product, 1));

        body.Data().GetProperty("available").GetBoolean().ShouldBeTrue();
        body.Data().GetProperty("localZonePriority").GetString().ShouldBe("both");
    }
}
