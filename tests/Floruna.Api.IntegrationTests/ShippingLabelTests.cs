using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Shipping;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Frete nacional, Fase 2: gerar, consultar, atualizar e cancelar a etiqueta de um pedido. O Melhor Envio é falso.</summary>
[Collection(ApiCollection.Name)]
public sealed class ShippingLabelTests(FlorunaApiFactory factory)
{
    private const string ValidCpf = "529.982.247-25";

    private readonly FakeMelhorEnvioClient _fake = ResetFake(factory);

    private static FakeMelhorEnvioClient ResetFake(FlorunaApiFactory factory)
    {
        var fake = factory.Services.GetRequiredService<FakeMelhorEnvioClient>();
        fake.Reset();
        return fake;
    }

    private static object Settings(bool nonCommercial = true) => new
    {
        enabled = true,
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
        extraProductionDays = 2,
        defaultPackage = new { weightGrams = 500, heightCm = 10, widthCm = 20, lengthCm = 20 },
        enabledServices = Array.Empty<string>(),
        fallbackMode = "flat_rate",
        fallbackMessage = "Combinamos o frete pelo WhatsApp.",
        localZonePriority = "both",
        nonCommercial,
    };

    private HttpClient Browser() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string StateFrom(string authorizeUrl) => Uri.UnescapeDataString(authorizeUrl[(authorizeUrl.IndexOf("state=", StringComparison.Ordinal) + 6)..]);

    private async Task<StoreKit> ConnectedStoreAsync(bool nonCommercial = true)
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(nonCommercial))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var started = await store.Admin.PostAsync("/api/v1/shipping/connection/start", null);
        using var startedBody = await started.ReadJsonAsync();
        var url = startedBody.Data().GetProperty("authorizeUrl").GetString()!;
        (await Browser().GetAsync($"/api/v1/shipping/oauth/callback?code=abc&state={Uri.EscapeDataString(StateFrom(url))}")).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return store;
    }

    private static async Task<string> ProductAsync(StoreKit store)
    {
        var id = await store.ProductAsync(stock: 20, price: 10_000);
        (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = 500, heightCm = 10, widthCm = 20, lengthCm = 20 })).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    private static async Task<(string Id, string Token)> PlaceAsync(StoreKit store, string product, object? shipping = null, string method = "entrega", int quantity = 2)
    {
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = "Maria Compradora",
            customerPhone = "(21) 99999-1111",
            customerEmail = "maria@example.com",
            items = new[] { new { productId = product, quantity } },
            deliveryMethod = method,
            address = method == "entrega"
                ? new
                {
                    recipientName = "Maria Compradora",
                    street = "Rua Sete de Setembro",
                    number = "10",
                    complement = "apto 2",
                    neighborhood = "Centro",
                    city = "Rio de Janeiro",
                    state = "RJ",
                    zipCode = "20040-020",
                    deliveryNotes = string.Empty,
                }
                : null,
            shipping,
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var order = body.Data().GetProperty("order");
        return (order.GetProperty("id").GetString()!, order.GetProperty("accessToken").GetString()!);
    }

    /// <summary>Pedido com frete do Melhor Envio (PAC), já confirmado: pronto para gerar a etiqueta.</summary>
    private async Task<(StoreKit Store, string OrderId, string Token)> ConfirmedOrderAsync(bool nonCommercial = true)
    {
        var store = await ConnectedStoreAsync(nonCommercial);
        var product = await ProductAsync(store);
        var (id, token) = await PlaceAsync(store, product, new { serviceId = "1", document = ValidCpf });
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{id}/status", new { status = "confirmado", expectedState = "pendente", idempotencyKey = Guid.NewGuid().ToString() }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        return (store, id, token);
    }

    private static async Task<(HttpStatusCode Status, JsonDocument Body)> GenerateAsync(StoreKit store, string orderId, object? body = null)
    {
        var response = await store.Admin.PostAsJsonAsync($"/api/v1/orders/{orderId}/shipping-label", body ?? new { });
        return (response.StatusCode, await response.ReadJsonAsync());
    }

    private static async Task<JsonElement> OrderShippingAsync(StoreKit store, string orderId, string? token = null)
    {
        using var body = token is null
            ? await (await store.Admin.GetAsync($"/api/v1/orders/{orderId}")).ReadJsonAsync()
            : await (await store.Shopper.GetAsync($"/api/v1/orders/{orderId}?token={token}")).ReadJsonAsync();
        return body.Data().GetProperty("order").GetProperty("shipping").Clone();
    }

    [Fact]
    public async Task Generating_a_label_walks_cart_payment_generation_and_mirrors_tracking_on_the_order()
    {
        var fake = _fake;
        var (store, orderId, token) = await ConfirmedOrderAsync();

        var (status, body) = await GenerateAsync(store, orderId);

        using (body)
        {
            status.ShouldBe(HttpStatusCode.OK, body.RootElement.ToString());
            var label = body.Data();
            label.GetProperty("status").GetString().ShouldBe("generated");
            label.GetProperty("trackingCode").GetString().ShouldBe("ME123456789BR");
            label.GetProperty("shipmentStatus").GetString().ShouldBe("released");
            label.GetProperty("priceCents").GetInt64().ShouldBe(1_890);
            label.GetProperty("printUrl").GetString().ShouldStartWith("https://sandbox.melhorenvio.test/imprimir/");
            label.GetProperty("lastError").GetString().ShouldBeEmpty();
        }

        fake.Carts.Count.ShouldBe(1);
        fake.Checkouts.Count.ShouldBe(1);
        fake.Generates.Count.ShouldBe(1);
        var shipment = fake.Carts[0];
        shipment.ServiceId.ShouldBe("1");
        shipment.NonCommercial.ShouldBeTrue();
        shipment.InvoiceKey.ShouldBeNull();
        shipment.InsuranceCents.ShouldBe(10_000); // pedido de R$ 200, mas envio não comercial segura no máximo R$ 100
        shipment.From.Document.ShouldBe("11222333000181");
        shipment.From.IsCompany.ShouldBeTrue();
        shipment.From.PostalCode.ShouldBe("01001000");
        shipment.To.Document.ShouldBe("52998224725");
        shipment.To.IsCompany.ShouldBeFalse();
        shipment.To.PostalCode.ShouldBe("20040020");
        shipment.To.StateAbbr.ShouldBe("RJ");
        shipment.To.Phone.ShouldBe("21999991111");
        shipment.Products.ShouldHaveSingleItem().Quantity.ShouldBe(2);
        shipment.Package.WeightGrams.ShouldBe(1_000);

        var staff = await OrderShippingAsync(store, orderId);
        staff.GetProperty("labelStatus").GetString().ShouldBe("generated");
        staff.GetProperty("trackingCode").GetString().ShouldBe("ME123456789BR");
        staff.GetProperty("labelUrl").GetString().ShouldStartWith("https://");

        // O comprador acompanha pelo código de rastreio, mas o link da etiqueta (tem o endereço) é só da equipe.
        var customer = await OrderShippingAsync(store, orderId, token);
        customer.GetProperty("trackingCode").GetString().ShouldBe("ME123456789BR");
        customer.TryGetProperty("labelUrl", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Repeating_the_request_is_harmless_and_never_buys_the_label_twice()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        (await GenerateAsync(store, orderId)).Body.Dispose();

        var (status, body) = await GenerateAsync(store, orderId);

        using (body)
        {
            status.ShouldBe(HttpStatusCode.OK);
            body.Data().GetProperty("status").GetString().ShouldBe("generated");
        }

        fake.Carts.Count.ShouldBe(1);
        fake.Checkouts.Count.ShouldBe(1);
        fake.Generates.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_payment_stops_with_the_reason_and_the_retry_resumes_without_a_second_cart()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        fake.OnCheckout = _ => Error.Conflict("MELHOR_ENVIO_REJECTED", "Saldo insuficiente na carteira do Melhor Envio.");

        var (failed, failedBody) = await GenerateAsync(store, orderId);

        using (failedBody)
        {
            failed.ShouldBe(HttpStatusCode.Conflict);
            failedBody.ErrorBody().GetProperty("message").GetString()!.ShouldContain("Saldo insuficiente");
        }

        using (var stuck = await (await store.Admin.GetAsync($"/api/v1/orders/{orderId}/shipping-label")).ReadJsonAsync())
        {
            stuck.Data().GetProperty("status").GetString().ShouldBe("carted");
            stuck.Data().GetProperty("lastError").GetString()!.ShouldContain("Saldo insuficiente");
        }

        fake.OnCheckout = _ => Result.Success();
        var (retry, retryBody) = await GenerateAsync(store, orderId);

        using (retryBody)
        {
            retry.ShouldBe(HttpStatusCode.OK);
            retryBody.Data().GetProperty("status").GetString().ShouldBe("generated");
            retryBody.Data().GetProperty("lastError").GetString().ShouldBeEmpty();
        }

        fake.Carts.Count.ShouldBe(1);
        fake.Checkouts.Count.ShouldBe(2);
        fake.Generates.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_missing_print_link_does_not_undo_a_paid_label_and_refresh_fills_the_tracking_later()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        fake.OnPrint = _ => Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "fora do ar");
        fake.OnTrack = _ => Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "fora do ar");

        var (status, body) = await GenerateAsync(store, orderId);

        using (body)
        {
            status.ShouldBe(HttpStatusCode.OK);
            body.Data().GetProperty("status").GetString().ShouldBe("generated");
            body.Data().GetProperty("trackingCode").GetString().ShouldBeEmpty();
            body.Data().GetProperty("printUrl").GetString().ShouldBeEmpty();
            body.Data().GetProperty("lastError").GetString()!.ShouldContain("impressão");
        }

        fake.OnPrint = id => $"https://sandbox.melhorenvio.test/imprimir/{id}";
        fake.OnTrack = _ => new MelhorEnvioTracking("posted", "ME999BR");
        var refreshed = await store.Admin.PostAsync($"/api/v1/orders/{orderId}/shipping-label/refresh", null);

        refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var refreshedBody = await refreshed.ReadJsonAsync();
        refreshedBody.Data().GetProperty("trackingCode").GetString().ShouldBe("ME999BR");
        refreshedBody.Data().GetProperty("shipmentStatus").GetString().ShouldBe("posted");
        refreshedBody.Data().GetProperty("printUrl").GetString().ShouldNotBeEmpty();
        refreshedBody.Data().GetProperty("lastError").GetString().ShouldBeEmpty();
        (await OrderShippingAsync(store, orderId)).GetProperty("trackingCode").GetString().ShouldBe("ME999BR");
    }

    [Fact]
    public async Task A_label_can_be_cancelled_and_generated_again_but_not_after_the_carrier_posted_it()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        (await GenerateAsync(store, orderId)).Body.Dispose();

        var cancelled = await store.Admin.DeleteAsync($"/api/v1/orders/{orderId}/shipping-label");

        cancelled.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var body = await cancelled.ReadJsonAsync())
        {
            body.Data().GetProperty("status").GetString().ShouldBe("cancelled");
        }

        fake.Cancels.Count.ShouldBe(1);
        var mirrored = await OrderShippingAsync(store, orderId);
        mirrored.GetProperty("labelStatus").GetString().ShouldBe("cancelled");
        mirrored.GetProperty("trackingCode").GetString().ShouldBeEmpty();
        (await store.Admin.DeleteAsync($"/api/v1/orders/{orderId}/shipping-label")).StatusCode.ShouldBe(HttpStatusCode.OK);
        fake.Cancels.Count.ShouldBe(1);

        var (again, againBody) = await GenerateAsync(store, orderId);
        using (againBody)
        {
            again.ShouldBe(HttpStatusCode.OK);
            againBody.Data().GetProperty("status").GetString().ShouldBe("generated");
        }

        fake.Carts.Count.ShouldBe(2);

        // Depois da postagem a transportadora já tem o objeto: o painel nem tenta cancelar.
        fake.OnTrack = _ => new MelhorEnvioTracking("posted", "ME123456789BR");
        (await store.Admin.PostAsync($"/api/v1/orders/{orderId}/shipping-label/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var refused = await store.Admin.DeleteAsync($"/api/v1/orders/{orderId}/shipping-label");
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var refusedBody = await refused.ReadJsonAsync();
        refusedBody.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_LABEL_CANNOT_CANCEL");
        fake.Cancels.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_cancellation_refused_by_the_carrier_keeps_the_label_and_says_so()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        (await GenerateAsync(store, orderId)).Body.Dispose();
        fake.OnCancel = _ => Error.Conflict("MELHOR_ENVIO_REJECTED", "A transportadora já coletou.");

        var refused = await store.Admin.DeleteAsync($"/api/v1/orders/{orderId}/shipping-label");

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var body = await refused.ReadJsonAsync();
        body.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_LABEL_CANNOT_CANCEL");
        using var label = await (await store.Admin.GetAsync($"/api/v1/orders/{orderId}/shipping-label")).ReadJsonAsync();
        label.Data().GetProperty("status").GetString().ShouldBe("generated");
    }

    [Fact]
    public async Task A_commercial_store_must_send_the_invoice_key_which_goes_to_the_cart()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync(nonCommercial: false);

        var (missing, missingBody) = await GenerateAsync(store, orderId);
        using (missingBody)
        {
            missing.ShouldBe(HttpStatusCode.BadRequest);
        }

        var (invalid, invalidBody) = await GenerateAsync(store, orderId, new { invoiceKey = "123" });
        using (invalidBody)
        {
            invalid.ShouldBe(HttpStatusCode.BadRequest);
        }

        fake.Carts.ShouldBeEmpty();

        var key = new string('3', 44);
        var (ok, okBody) = await GenerateAsync(store, orderId, new { invoiceKey = key });
        using (okBody)
        {
            ok.ShouldBe(HttpStatusCode.OK, okBody.RootElement.ToString());
        }

        fake.Carts.ShouldHaveSingleItem().InvoiceKey.ShouldBe(key);
        fake.Carts[0].NonCommercial.ShouldBeFalse();
    }

    [Fact]
    public async Task Only_a_confirmed_or_in_preparation_order_with_melhor_envio_shipping_can_get_a_label()
    {
        var fake = _fake;
        var store = await ConnectedStoreAsync();
        var product = await ProductAsync(store);

        var (pending, _) = await PlaceAsync(store, product, new { serviceId = "1", document = ValidCpf });
        var (early, earlyBody) = await GenerateAsync(store, pending);
        using (earlyBody)
        {
            early.ShouldBe(HttpStatusCode.Conflict);
            earlyBody.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_ORDER_NOT_READY");
        }

        var (pickup, _) = await PlaceAsync(store, product, method: "retirada");
        (await store.Admin.PatchAsJsonAsync($"/api/v1/orders/{pickup}/status", new { status = "confirmado", expectedState = "pendente", idempotencyKey = "p1" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (notMe, notMeBody) = await GenerateAsync(store, pickup);
        using (notMeBody)
        {
            notMe.ShouldBe(HttpStatusCode.Conflict);
            notMeBody.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_NOT_MELHOR_ENVIO");
        }

        (await store.Admin.GetAsync($"/api/v1/orders/{pickup}/shipping-label")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.PostAsJsonAsync($"/api/v1/orders/{Guid.NewGuid()}/shipping-label", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        fake.Carts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Labels_need_the_plan_and_a_connected_account()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        (await store.Admin.DeleteAsync("/api/v1/shipping/connection")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var (status, body) = await GenerateAsync(store, orderId);

        using (body)
        {
            status.ShouldBe(HttpStatusCode.Conflict);
            body.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_NOT_CONNECTED");
        }

        fake.Carts.ShouldBeEmpty();

        var free = await factory.CreateStoreOnPlanAsync(TenantPlan.Free);
        (await free.Admin.PostAsJsonAsync($"/api/v1/orders/{Guid.NewGuid()}/shipping-label", new { })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await free.Admin.GetAsync($"/api/v1/orders/{Guid.NewGuid()}/shipping-label")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_refused_token_is_reported_as_not_connected_never_as_an_expired_session()
    {
        var fake = _fake;
        var (store, orderId, _) = await ConfirmedOrderAsync();
        fake.OnAddToCart = (_, _) => Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "recusado");
        fake.OnRefresh = _ => Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "revogado");

        var (status, body) = await GenerateAsync(store, orderId);

        using (body)
        {
            status.ShouldBe(HttpStatusCode.Conflict);
            body.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_NOT_CONNECTED");
        }
    }

    [Fact]
    public async Task The_store_ships_with_a_content_declaration_by_default_and_the_setting_can_be_changed_and_kept()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        using (var blank = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync())
        {
            blank.Data().GetProperty("settings").GetProperty("nonCommercial").GetBoolean().ShouldBeTrue();
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(nonCommercial: false))).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var commercial = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync())
        {
            commercial.Data().GetProperty("settings").GetProperty("nonCommercial").GetBoolean().ShouldBeFalse();
        }

        // Quem não manda o campo (cliente antigo do painel) não troca o regime por engano.
        var withoutField = (object)new
        {
            enabled = true,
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
            extraProductionDays = 2,
            defaultPackage = new { weightGrams = 500, heightCm = 10, widthCm = 20, lengthCm = 20 },
            enabledServices = Array.Empty<string>(),
            fallbackMode = "flat_rate",
            fallbackMessage = "x",
            localZonePriority = "both",
        };
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", withoutField)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var kept = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync();
        kept.Data().GetProperty("settings").GetProperty("nonCommercial").GetBoolean().ShouldBeFalse();
    }
}
