using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Fiscal;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Fiscal;
using Floruna.Infrastructure.Outbox;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Floruna.Api.IntegrationTests;

/// <summary>Worker de emissão fiscal: consome a fila, chama o provedor (falso) e leva o documento de pendente a autorizado ou rejeitado.</summary>
[Collection(ApiCollection.Name)]
public sealed class FiscalEmitTests(FlorunaApiFactory factory) : IDisposable
{
    private readonly List<StoreKit> _stores = [];

    /// <summary>
    /// Outras classes olham a outbox inteira (contam pendentes e mortas): o que este teste deixa na fila é dado como processado ao
    /// final, e o provedor falso volta ao padrão.
    /// </summary>
    public void Dispose()
    {
        Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "authorized", "chave44", "10", "1", "proto", "https://danfe", "https://xml", string.Empty);
        Provider.OnXml = null;
        Provider.OnCancellationXml = null;
        Provider.EmitsOnlineOrders = true;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Floruna.Infrastructure.Persistence.FlorunaDbContext>();
        foreach (var store in _stores)
        {
            db.Database.ExecuteSqlRaw("UPDATE outbox_messages SET state = 'Processed', locked_until = NULL WHERE tenant_id = {0} AND state <> 'Processed'", store.TenantId);
        }
    }

    private FakeFiscalProvider Provider => factory.Services.GetRequiredService<FakeFiscalProvider>();

    private static object Profile(bool draft = false) => new
    {
        enabled = true,
        draftMode = draft,
        environment = "homologacao",
        cnpj = "12345678000199",
        razaoSocial = "Flores Reais LTDA",
        inscricaoEstadual = "123456789",
        regime = "simples",
        certificateA1 = "CERT-BASE64",
        certificatePassword = "senha-do-cert",
        csc = "CSC-123",
        cscId = "1",
        docTypeDefault = "nfce",
        pdvFiscalDefault = false,
        street = "Rua das Flores",
        number = "100",
        neighborhood = "Centro",
        city = "São Paulo",
        state = "SP",
        zipCode = "01001000",
    };

    private async Task<(StoreKit Store, string OrderId)> QueuedAsync()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (orderId, _) = await store.PlaceAsync(await store.TaxedProductAsync(price: 12_500));
        await store.SeedAsync(async (db, _) =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == new OrderId(Guid.Parse(orderId)));
            order.PaymentStatusChanged("approved", DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });
        using var retry = await (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).ReadJsonAsync();
        retry.Data().GetProperty("queued").GetBoolean().ShouldBeTrue();
        return (store, orderId);
    }

    private async Task DrainOutboxAsync()
    {
        var processor = factory.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }
    }

    private static async Task<FiscalDocument> DocumentAsync(StoreKit store)
    {
        FiscalDocument? document = null;
        await store.SeedAsync(async (db, _) => document = await db.FiscalDocuments.AsNoTracking().SingleAsync());
        return document!;
    }

    private static Task MakeOutboxDueAsync(StoreKit store) =>
        store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync(
            "UPDATE outbox_messages SET next_attempt_at = now() - interval '1 second' WHERE state = 'Pending' AND tenant_id = {0} AND type LIKE '%FiscalEmitRequested'", store.TenantId));

    [Fact]
    public async Task The_queued_document_is_emitted_with_the_decrypted_profile_and_becomes_authorized()
    {
        var (store, orderId) = await QueuedAsync();
        Provider.Emissions.Clear();
        Provider.OnEmit = _ => new FiscalEmitResult("prov-77", "authorized", "35260112345678000199650010000000101000000019", "10", "1", "proto-1", "https://danfe/1", "https://xml/1", string.Empty);
        (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Pendente);

        await DrainOutboxAsync();

        var sent = Provider.Emissions.ShouldHaveSingleItem();
        sent.IdempotencyKey.ShouldBe($"order:{orderId}");
        sent.DocType.ShouldBe("nfe"); // venda pela internet
        sent.Environment.ShouldBe("homologacao");
        sent.Issuer.Cnpj.ShouldBe("12345678000199");
        sent.Issuer.CertificateA1.ShouldBe("CERT-BASE64");
        sent.Issuer.CertificatePassword.ShouldBe("senha-do-cert");
        sent.Issuer.Csc.ShouldBe("CSC-123");
        sent.Issuer.Address.ZipCode.ShouldBe("01001000");
        sent.Order.Id.ShouldBe(orderId);
        sent.Order.Subtotal.ShouldBe(12_500);
        sent.Order.Origin.ShouldBe("online");
        sent.Order.Total.ShouldBe(sent.Order.Subtotal - sent.Order.Discount + sent.Order.DeliveryFee + sent.Order.GiftCardFee - sent.Order.Cashback);
        sent.Order.Payments.ShouldHaveSingleItem().ShouldBe(new FiscalPayment("pix", sent.Order.Total));
        var line = sent.Order.Items.ShouldHaveSingleItem();
        line.UnitPrice.ShouldBe(12_500);
        (line.Ncm, line.Origem, line.Cfop, line.Csosn, line.Unidade).ShouldBe(("06031900", "0", "5102", "102", "un")); // tributação do produto vai junto

        var document = await DocumentAsync(store);
        document.Status.ShouldBe(FiscalStatuses.Autorizada);
        document.ProviderId.ShouldBe("prov-77");
        document.Chave.ShouldBe("35260112345678000199650010000000101000000019");
        document.Protocolo.ShouldBe("proto-1");
        document.DanfeUrl.ShouldBe("https://danfe/1");
        document.AuthorizedAt.ShouldNotBeNull();
        document.LastError.ShouldBeEmpty();

        // Reprocessar não emite de novo.
        await DrainOutboxAsync();
        Provider.Emissions.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_rejection_keeps_the_reason_and_waits_for_a_manual_retry_with_a_new_key()
    {
        var (store, orderId) = await QueuedAsync();
        Provider.Emissions.Clear();
        Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "rejected", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "NCM inválido");

        await DrainOutboxAsync();

        var rejected = await DocumentAsync(store);
        rejected.Status.ShouldBe(FiscalStatuses.Rejeitada);
        rejected.LastError.ShouldBe("NCM inválido");
        await store.SeedAsync(async (db, _) =>
        {
            var message = await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.TenantId == store.TenantId && m.Type.EndsWith("FiscalEmitRequested"));
            message.State.ShouldBe(OutboxState.Processed); // recusa não se repete sozinha
        });

        Provider.OnEmit = _ => new FiscalEmitResult("prov-2", "authorized", "chave", "11", "1", "proto", "https://d", "https://x", string.Empty);
        (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await DrainOutboxAsync();

        var authorized = await DocumentAsync(store);
        authorized.Status.ShouldBe(FiscalStatuses.Autorizada);
        authorized.LastError.ShouldBeEmpty();
        Provider.Emissions.Where(e => e.Order.Id == orderId).Select(e => e.IdempotencyKey).ShouldBe([$"order:{orderId}", $"order:{orderId}:1"]);
    }

    [Fact]
    public async Task A_rejection_warns_the_alert_emails_of_the_store_once()
    {
        var (store, _) = await QueuedAsync();
        string first = $"a-{Guid.NewGuid():N}@loja.test", second = $"b-{Guid.NewGuid():N}@loja.test";
        (await store.Admin.PutAsJsonAsync("/api/v1/settings", new { alertEmails = $"{first}, {second}; {first}" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var mail = new CapturingEmailTransport();
        using var api = factory.WithEmail(mail);
        api.Services.GetRequiredService<FakeFiscalProvider>().OnEmit = _ => new FiscalEmitResult("prov-1", "rejected", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "NCM inválido");

        var processor = api.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }

        foreach (var to in new[] { first, second })
        {
            var warning = await mail.WaitForAsync(to);
            warning.Subject.ShouldContain("Nota fiscal recusada");
            warning.TextBody.ShouldContain("NCM inválido");
            warning.TextBody.ShouldNotContain("fiscalRejected.");
            mail.CountTo(to).ShouldBe(1);
        }
    }

    [Fact]
    public async Task A_document_still_processing_stays_pending_with_the_provider_id_until_authorized()
    {
        var (store, orderId) = await QueuedAsync();
        Provider.Emissions.Clear();
        Provider.OnEmit = _ => new FiscalEmitResult("prov-9", "processing", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        await DrainOutboxAsync();

        var waiting = await DocumentAsync(store);
        waiting.Status.ShouldBe(FiscalStatuses.Pendente);
        waiting.ProviderId.ShouldBe("prov-9");
        waiting.LastError.ShouldBe("Aguardando autorização do provedor.");

        Provider.OnEmit = _ => new FiscalEmitResult("prov-9", "authorized", "chave", "12", "1", "proto", "https://d", "https://x", string.Empty);
        await MakeOutboxDueAsync(store);
        await DrainOutboxAsync();
        (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Autorizada);
        Provider.Emissions.Where(e => e.Order.Id == orderId).Select(e => e.IdempotencyKey).ShouldBe([$"order:{orderId}", $"order:{orderId}"]); // mesma chave: não pode sair segunda nota
        Provider.Emissions.Where(e => e.Order.Id == orderId).Select(e => e.PendingProviderId).ShouldBe([string.Empty, "prov-9"]); // a segunda pergunta pela primeira
    }

    [Fact]
    public async Task A_provider_failure_never_invents_success_and_the_exhausted_queue_leaves_the_document_rejected()
    {
        var (store, _) = await QueuedAsync();
        Provider.Emissions.Clear();
        Provider.OnEmit = _ => Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "Provedor fiscal não configurado na plataforma.");
        try
        {
            await DrainOutboxAsync();
            var failed = await DocumentAsync(store);
            failed.Status.ShouldBe(FiscalStatuses.Rejeitada);
            failed.LastError.ShouldBe("Provedor fiscal não configurado na plataforma.");

            await store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync(
                $"UPDATE outbox_messages SET attempts = {OutboxProcessor.MaxAttempts - 1}, next_attempt_at = now() - interval '1 second' WHERE state = 'Pending' AND tenant_id = {{0}} AND type LIKE '%FiscalEmitRequested'", store.TenantId));
            await DrainOutboxAsync();

            await store.SeedAsync(async (db, _) =>
                (await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.TenantId == store.TenantId && m.Type.EndsWith("FiscalEmitRequested"))).State.ShouldBe(OutboxState.Dead));
            (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Rejeitada);

            // O retry manual abre uma nova fila e dá certo quando o provedor volta.
            Provider.OnEmit = _ => new FiscalEmitResult("prov-3", "authorized", "chave", "13", "1", "proto", "https://d", "https://x", string.Empty);
            var orderId = (await DocumentAsync(store)).OrderId;
            (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await DrainOutboxAsync();
            (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Autorizada);
        }
        finally
        {
            Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "authorized", "chave44", "10", "1", "proto", "https://danfe", "https://xml", string.Empty);
        }
    }

    [Fact]
    public async Task An_unknown_provider_status_is_treated_as_a_rejection()
    {
        var (store, _) = await QueuedAsync();
        Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "banana", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        try
        {
            await DrainOutboxAsync();
            var document = await DocumentAsync(store);
            document.Status.ShouldBe(FiscalStatuses.Rejeitada);
            document.LastError.ShouldContain("banana");
        }
        finally
        {
            Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "authorized", "chave44", "10", "1", "proto", "https://danfe", "https://xml", string.Empty);
        }
    }

    [Fact]
    public async Task One_stores_emission_does_not_touch_another_stores_document()
    {
        var (store, _) = await QueuedAsync();
        var (other, _) = await QueuedAsync();
        Provider.OnEmit = _ => new FiscalEmitResult("prov-1", "authorized", "chave", "1", "1", "proto", "https://d", "https://x", string.Empty);

        // A fila da outra loja fica para daqui a uma hora: só o documento desta loja anda.
        await other.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync("UPDATE outbox_messages SET next_attempt_at = now() + interval '1 hour' WHERE tenant_id = {0} AND type LIKE '%FiscalEmitRequested'", other.TenantId));
        await DrainOutboxAsync();

        (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Autorizada);
        (await DocumentAsync(other)).Status.ShouldBe(FiscalStatuses.Pendente);
        await other.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync("UPDATE outbox_messages SET next_attempt_at = now() WHERE tenant_id = {0} AND type LIKE '%FiscalEmitRequested'", other.TenantId));
        await DrainOutboxAsync();
        (await DocumentAsync(other)).Status.ShouldBe(FiscalStatuses.Autorizada);
    }

    [Fact]
    public async Task Confirming_the_payment_requests_the_emission_on_its_own_for_an_operational_store()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PutAsJsonAsync("/api/v1/settings/payments", new { pixKey = "pix@loja.com.br", pixReceiverName = "Flora e Lis", pixCity = "Sao Paulo" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (orderId, _) = await store.PlaceAsync(await store.TaxedProductAsync(price: 20_000));
        using var intent = await store.GetJsonAsync($"/api/v1/payments/intents?orderId={orderId}");
        var intentId = intent.Data().GetProperty("paymentIntent").GetProperty("id").GetString();
        Provider.Emissions.Clear();

        var confirm = await store.Admin.PostAsJsonAsync($"/api/v1/payments/intents/{intentId}/confirm-manual", new
        {
            amount = 20_000,
            externalId = "E1",
            evidence = new { type = "pix_receipt", reference = "E1", note = "conferido" },
            idempotencyKey = "k1",
        });
        confirm.StatusCode.ShouldBe(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync());
        await DrainOutboxAsync();

        var document = await DocumentAsync(store);
        document.OrderId.ToString().ShouldBe(orderId);
        document.Status.ShouldBe(FiscalStatuses.Autorizada);
        Provider.Emissions.Count(e => e.Order.Id == orderId).ShouldBe(1);
    }

    [Fact]
    public async Task A_delivery_from_a_store_that_issues_notes_asks_for_the_buyer_document_and_sends_it_to_the_note()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        var product = await store.TaxedProductAsync(price: 20_000);
        async Task<bool> RequiredAsync()
        {
            using var settings = await store.GetJsonAsync("/api/v1/settings", store.Shopper);
            return settings.Data().GetProperty("settings").GetProperty("buyerDocumentRequired").GetBoolean();
        }

        Task<HttpResponseMessage> DeliverAsync(string? buyerDocument) => store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            idempotencyKey = Guid.NewGuid().ToString(),
            customerName = "Maria Compradora",
            customerPhone = "11999990000",
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "entrega",
            address = new { recipientName = "Mãe", street = "Rua das Flores", number = "10", neighborhood = "Centro", city = "São Paulo", state = "SP", zipCode = "01310-100" },
            deliveryDate = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            deliveryTimeWindow = "tarde",
            buyerDocument,
        });
        async Task<string> StoredDocumentAsync(HttpResponseMessage response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            using var body = await response.ReadJsonAsync();
            var id = new OrderId(Guid.Parse(body.Data().GetProperty("order").GetProperty("id").GetString()!));
            var stored = string.Empty;
            await store.SeedAsync(async (db, _) => stored = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id)).BuyerDocument);
            return stored;
        }

        // Sem perfil fiscal a loja não emite: não pede, e o que vier não é guardado.
        (await RequiredAsync()).ShouldBeFalse();
        (await StoredDocumentAsync(await DeliverAsync("529.982.247-25"))).ShouldBeEmpty();

        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await RequiredAsync()).ShouldBeTrue();
        (await DeliverAsync(null)).IsSuccessStatusCode.ShouldBeFalse();
        (await DeliverAsync("111.111.111-11")).IsSuccessStatusCode.ShouldBeFalse();
        await store.PlaceAsync(product); // retirada não pede

        var placed = await DeliverAsync("529.982.247-25");
        (await StoredDocumentAsync(placed)).ShouldBe("52998224725");
        using var json = await placed.ReadJsonAsync();
        json.RootElement.GetRawText().ShouldNotContain("52998224725"); // a resposta pública não devolve o documento
        var orderId = json.Data().GetProperty("order").GetProperty("id").GetString()!;
        await store.SeedAsync(async (db, _) =>
        {
            (await db.Orders.SingleAsync(o => o.Id == new OrderId(Guid.Parse(orderId)))).PaymentStatusChanged("approved", DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });
        (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await DrainOutboxAsync();

        var sent = Provider.Emissions.Single(e => e.Order.Id == orderId);
        sent.DocType.ShouldBe("nfe");
        var buyer = sent.Order.Buyer.ShouldNotBeNull();
        (buyer.Document, buyer.Name, buyer.Address!.City, buyer.Address.State).ShouldBe(("52998224725", "Maria Compradora", "São Paulo", "SP"));
    }

    [Fact]
    public async Task A_paid_online_order_asks_for_no_note_when_the_provider_cannot_issue_it()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PutAsJsonAsync("/api/v1/settings/payments", new { pixKey = "pix@loja.com.br", pixReceiverName = "Flora e Lis", pixCity = "Sao Paulo" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (orderId, _) = await store.PlaceAsync(await store.TaxedProductAsync(price: 20_000));
        using var intent = await store.GetJsonAsync($"/api/v1/payments/intents?orderId={orderId}");
        var intentId = intent.Data().GetProperty("paymentIntent").GetProperty("id").GetString();
        (await store.Admin.PostAsJsonAsync($"/api/v1/payments/intents/{intentId}/confirm-manual", new
        {
            amount = 20_000,
            externalId = "E3",
            evidence = new { type = "pix_receipt", reference = "E3", note = "conferido" },
            idempotencyKey = "k3",
        })).StatusCode.ShouldBe(HttpStatusCode.OK);
        Provider.EmitsOnlineOrders = false;
        await DrainOutboxAsync();

        await store.SeedAsync(async (db, _) => (await db.FiscalDocuments.CountAsync()).ShouldBe(0));
    }

    [Fact]
    public async Task A_store_without_an_operational_profile_gets_no_automatic_emission()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(draft: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PutAsJsonAsync("/api/v1/settings/payments", new { pixKey = "pix@loja.com.br", pixReceiverName = "Flora e Lis", pixCity = "Sao Paulo" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (orderId, _) = await store.PlaceAsync(await store.TaxedProductAsync(price: 20_000));
        using var intent = await store.GetJsonAsync($"/api/v1/payments/intents?orderId={orderId}");
        var intentId = intent.Data().GetProperty("paymentIntent").GetProperty("id").GetString();
        (await store.Admin.PostAsJsonAsync($"/api/v1/payments/intents/{intentId}/confirm-manual", new
        {
            amount = 20_000,
            externalId = "E2",
            evidence = new { type = "pix_receipt", reference = "E2", note = "conferido" },
            idempotencyKey = "k2",
        })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await DrainOutboxAsync();

        await store.SeedAsync(async (db, _) => (await db.FiscalDocuments.CountAsync()).ShouldBe(0));
    }

    [Fact]
    public async Task The_real_provider_without_platform_configuration_answers_unavailable_and_never_calls_out()
    {
        var provider = new HttpFiscalProvider(new HttpClient(new ThrowingHandler()), Options.Create(new FiscalProviderOptions()), new TestEnvironment());
        var request = new FiscalEmitRequest("order:1", "homologacao", "nfce", new FiscalIssuer("1", "r", "ie", "simples", new FiscalAddress("a", "1", string.Empty, "b", "c", "SP", "01001000"), "c", "p", "s", "1"), new FiscalOrderPayload("1", 1, 0, 1, string.Empty, []));

        var result = await provider.EmitAsync(request, default);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Unavailable);
        result.Error.Message.ShouldBe("Provedor fiscal não configurado na plataforma.");
    }

    [Fact]
    public async Task The_real_provider_posts_the_document_with_the_token_and_reads_the_answer()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{\"id\":\"p1\",\"status\":\"authorized\",\"chave\":\"c\",\"numero\":\"7\"}");
        var provider = new HttpFiscalProvider(new HttpClient(handler), Options.Create(new FiscalProviderOptions { ProviderUrl = "https://fiscal.test/api/", ProviderToken = "tok" }), new TestEnvironment());
        var request = new FiscalEmitRequest("order:9", "homologacao", "nfce", new FiscalIssuer("1", "r", "ie", "simples", new FiscalAddress("a", "1", string.Empty, "b", "c", "SP", "01001000"), "c", "p", "s", "1"), new FiscalOrderPayload("9", 1, 0, 1, string.Empty, []));

        var result = await provider.EmitAsync(request, default);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe("authorized");
        result.Value.Numero.ShouldBe("7");
        handler.Url.ShouldBe("https://fiscal.test/api/documents");
        handler.Authorization.ShouldBe("Bearer tok");
        handler.Body.ShouldContain("\"idempotencyKey\":\"order:9\"");

        var failing = new HttpFiscalProvider(new HttpClient(new RecordingHandler(HttpStatusCode.BadRequest, "{\"message\":\"CNPJ inválido\"}")), Options.Create(new FiscalProviderOptions { ProviderUrl = "https://fiscal.test", ProviderToken = "tok" }), new TestEnvironment());
        var refused = await failing.EmitAsync(request, default);
        refused.IsFailure.ShouldBeTrue();
        refused.Error.Message.ShouldBe("CNPJ inválido");
        refused.Error.Type.ShouldBe(ErrorType.Upstream);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("não deveria chamar a rede");
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Url { get; private set; }

        public string? Authorization { get; private set; }

        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization!.ToString();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = ".";

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static async Task<(string Name, byte[] Content)> FileAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var json = await response.ReadJsonAsync();
        return (json.Data().GetProperty("fileName").GetString()!, json.Data().GetProperty("contentBase64").GetBytesFromBase64());
    }

    private static async Task<Dictionary<string, string>> ZipAsync(StoreKit store)
    {
        var month = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo")).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var (name, content) = await FileAsync(await store.Admin.GetAsync($"/api/v1/fiscal/xml?month={month}"));
        name.ShouldBe($"notas-fiscais-{month}.zip");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(content));
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    [Fact]
    public async Task The_authorized_xml_is_stored_and_shown_on_the_order_and_survives_a_cancel_and_a_new_note()
    {
        const string first = "35260112345678000199650010000000201000000019";
        const string second = "35260112345678000199650010000000211000000014";
        var (store, orderId) = await QueuedAsync();
        Provider.OnEmit = r => new FiscalEmitResult(
            r.IdempotencyKey.EndsWith(":1", StringComparison.Ordinal) ? "xml-2" : "xml-1", "authorized",
            r.IdempotencyKey.EndsWith(":1", StringComparison.Ordinal) ? second : first, "20", "1", "proto", "https://danfe/x", "", string.Empty);
        await DrainOutboxAsync();

        using (var order = await (await store.Admin.GetAsync($"/api/v1/orders/{orderId}")).ReadJsonAsync())
        {
            var fiscal = order.Data().GetProperty("order").GetProperty("fiscal");
            fiscal.GetProperty("status").GetString().ShouldBe("autorizada");
            fiscal.GetProperty("danfeUrl").GetString().ShouldBe("https://danfe/x");
            fiscal.GetProperty("hasXml").GetBoolean().ShouldBeTrue();
        }

        using (var list = await (await store.Admin.GetAsync("/api/v1/orders")).ReadJsonAsync())
        {
            list.Data().GetProperty("orders")[0].GetProperty("fiscal").GetProperty("chave").GetString().ShouldBe(first);
        }

        var (name, content) = await FileAsync(await store.Admin.GetAsync($"/api/v1/fiscal/orders/{orderId}/xml"));
        name.ShouldBe($"{first}-procNFe.xml");
        System.Text.Encoding.UTF8.GetString(content).ShouldBe($"<nfeProc>{first}</nfeProc>");

        var (pdfName, pdf) = await FileAsync(await store.Admin.GetAsync($"/api/v1/fiscal/orders/{orderId}/danfe"));
        pdfName.ShouldBe($"{first}-danfe.pdf");
        System.Text.Encoding.UTF8.GetString(pdf).ShouldBe("%PDF xml-1");
        (await store.Shopper.GetAsync($"/api/v1/fiscal/orders/{orderId}/danfe")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Retry de nota autorizada não mexe nela.
        using (var retry = await (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).ReadJsonAsync())
        {
            retry.Data().GetProperty("queued").GetBoolean().ShouldBeFalse();
        }

        (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Autorizada);

        (await store.Admin.PostAsJsonAsync($"/api/v1/fiscal/orders/{orderId}/cancel", new { reason = "Venda desfeita no balcão" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await DrainOutboxAsync();

        var last = Provider.Emissions.Last(e => e.Order.Id == orderId);
        (last.IdempotencyKey, last.PendingProviderId).ShouldBe(($"order:{orderId}:1", string.Empty)); // nota nova, não a cancelada
        var archive = await ZipAsync(store);
        archive.Keys.ShouldBe([$"canceladas/{first}-procNFe.xml", $"canceladas/{first}-procEventoNFe.xml", $"{second}-procNFe.xml"], ignoreOrder: true);
        archive[$"canceladas/{first}-procEventoNFe.xml"].ShouldBe($"<procEventoNFe>{first}</procEventoNFe>");

        // Outra loja não vê nada disso.
        var other = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        (await other.Admin.GetAsync($"/api/v1/fiscal/orders/{orderId}/xml")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_failed_or_wrong_xml_download_repeats_without_emitting_again_and_the_export_says_what_is_missing()
    {
        const string key = "35260112345678000199650010000000301000000018";
        var (store, orderId) = await QueuedAsync();
        Provider.OnEmit = _ => new FiscalEmitResult("xml-3", "authorized", key, "30", "1", "proto", "https://danfe/y", "", string.Empty);
        Provider.OnXml = _ => "<nfeProc>outra nota</nfeProc>";
        await DrainOutboxAsync();

        (await DocumentAsync(store)).Status.ShouldBe(FiscalStatuses.Autorizada); // a nota saiu, mesmo sem o arquivo
        (await store.Admin.GetAsync($"/api/v1/fiscal/orders/{orderId}/xml")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ZipAsync(store)).ShouldHaveSingleItem().Value.ShouldContain(key);

        Provider.OnXml = null;
        await store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync(
            "UPDATE outbox_messages SET next_attempt_at = now() - interval '1 second' WHERE state = 'Pending' AND tenant_id = {0} AND type LIKE '%FiscalNoteAuthorized'", store.TenantId));
        await DrainOutboxAsync();

        (await ZipAsync(store)).Keys.ShouldBe([$"{key}-procNFe.xml"]);
        Provider.Emissions.Count(e => e.Order.Id == orderId).ShouldBe(1);
    }

    [Fact]
    public async Task A_cancellation_event_that_has_not_arrived_is_reported_as_missing_and_fetched_later()
    {
        const string key = "35260112345678000199650010000000401000000017";
        var (store, orderId) = await QueuedAsync();
        Provider.OnEmit = _ => new FiscalEmitResult("xml-4", "authorized", key, "40", "1", "proto", "", "", string.Empty);
        Provider.OnCancellationXml = _ => "<procEventoNFe>outra nota</procEventoNFe>";
        await DrainOutboxAsync();
        (await store.Admin.PostAsJsonAsync($"/api/v1/fiscal/orders/{orderId}/cancel", new { reason = "Venda desfeita no balcão" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await DrainOutboxAsync();

        var incomplete = await ZipAsync(store);
        incomplete.Keys.ShouldBe([$"canceladas/{key}-procNFe.xml", "FALTANDO.txt"], ignoreOrder: true);
        incomplete["FALTANDO.txt"].ShouldContain($"{key} (evento de cancelamento)");

        Provider.OnCancellationXml = null;
        await store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync(
            "UPDATE outbox_messages SET next_attempt_at = now() - interval '1 second' WHERE state = 'Pending' AND tenant_id = {0} AND type LIKE '%FiscalNoteCancelled'", store.TenantId));
        await DrainOutboxAsync();

        (await ZipAsync(store)).Keys.ShouldBe([$"canceladas/{key}-procNFe.xml", $"canceladas/{key}-procEventoNFe.xml"], ignoreOrder: true);
    }

    [Fact]
    public async Task The_buyer_sees_the_note_but_not_the_internal_reason()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var (orderId, token) = await store.PlaceAsync(await store.TaxedProductAsync(price: 5_000));
        await store.SeedAsync(async (db, _) =>
        {
            var document = FiscalDocument.CreateFor(new TenantId(store.TenantId), Guid.Parse(orderId), DateTimeOffset.UtcNow);
            document.Reject("NCM inexistente", DateTimeOffset.UtcNow);
            db.FiscalDocuments.Add(document);
            await db.SaveChangesAsync();
        });

        using var order = await (await store.Shopper.GetAsync($"/api/v1/orders/{orderId}?token={token}")).ReadJsonAsync();
        var fiscal = order.Data().GetProperty("order").GetProperty("fiscal");
        fiscal.GetProperty("status").GetString().ShouldBe("rejeitada");
        fiscal.TryGetProperty("lastError", out _).ShouldBeFalse();
        (await store.Admin.GetAsync("/api/v1/fiscal/xml?month=2020-01")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await store.Admin.GetAsync("/api/v1/fiscal/xml?month=janeiro")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
