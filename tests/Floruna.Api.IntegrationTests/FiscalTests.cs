using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Fiscal;
using Floruna.Application.Payments;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Perfil fiscal com segredos cifrados, repetir e cancelar o documento de um pedido. O provedor é falso.</summary>
[Collection(ApiCollection.Name)]
public sealed class FiscalTests(FlorunaApiFactory factory)
{
    private static object Profile(bool enabled = true, bool draft = true, string environment = "homologacao", string? cert = "CERT-BASE64", string? password = "senha-do-cert", string? csc = "CSC-123") => new
    {
        enabled,
        draftMode = draft,
        environment,
        cnpj = "12345678000199",
        razaoSocial = "Flores Reais LTDA",
        inscricaoEstadual = "123456789",
        regime = "simples",
        certificateA1 = cert,
        certificatePassword = password,
        csc,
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

    private async Task<(StoreKit Store, string OrderId)> PaidOrderAsync(TenantPlan plan = TenantPlan.Complete, bool paid = true)
    {
        var store = await factory.CreateStoreOnPlanAsync(plan);
        var (orderId, _) = await store.PlaceAsync(await store.TaxedProductAsync());
        if (paid)
        {
            await store.SeedAsync(async (db, _) =>
            {
                var order = await db.Orders.SingleAsync(o => o.Id == new OrderId(Guid.Parse(orderId)));
                order.PaymentStatusChanged("approved", DateTimeOffset.UtcNow);
                await db.SaveChangesAsync();
            });
        }

        return (store, orderId);
    }

    [Fact]
    public async Task Without_a_profile_the_store_sees_what_is_missing()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        using var body = await store.GetJsonAsync("/api/v1/fiscal/profile");
        body.Data().GetProperty("profile").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        body.Data().GetProperty("allowed").GetBoolean().ShouldBeTrue();
        body.Data().GetProperty("readiness").EnumerateArray().Select(e => e.GetString()).ShouldBe(["CNPJ ausente", "certificado A1 ausente", "endereço fiscal ausente"]);
    }

    [Fact]
    public async Task The_profile_is_saved_with_encrypted_secrets_that_never_come_back()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var saved = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile());
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        using (var body = await saved.ReadJsonAsync())
        {
            var profile = body.Data().GetProperty("profile");
            profile.GetProperty("hasCertificate").GetBoolean().ShouldBeTrue();
            profile.GetProperty("hasCsc").GetBoolean().ShouldBeTrue();
            profile.TryGetProperty("certificateA1", out _).ShouldBeFalse();
            profile.TryGetProperty("csc", out _).ShouldBeFalse();
            profile.TryGetProperty("certificatePassword", out _).ShouldBeFalse();
            body.Data().GetProperty("readiness").GetArrayLength().ShouldBe(0);
        }

        await store.SeedAsync(async (db, tenant) =>
        {
            var stored = await db.FiscalProfiles.AsNoTracking().SingleAsync();
            stored.CertificateA1.ShouldNotContain("CERT-BASE64");
            var protector = factory.Services.GetRequiredService<ISecretProtector>();
            protector.Unprotect(stored.CertificateA1, FiscalSecretContexts.Field(tenant, "certificateA1")).ShouldBe("CERT-BASE64");
            protector.Unprotect(stored.Csc, FiscalSecretContexts.Field(tenant, "csc")).ShouldBe("CSC-123");
        });

        // Segredo ausente ou vazio mantém o guardado.
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(cert: null, password: "  ", csc: ""))).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var again = await store.GetJsonAsync("/api/v1/fiscal/profile");
        again.Data().GetProperty("profile").GetProperty("hasCertificate").GetBoolean().ShouldBeTrue();
        again.Data().GetProperty("profile").GetProperty("hasCertificatePassword").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task The_numbering_is_kept_when_absent_and_refused_out_of_range()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);

        async Task<(HttpStatusCode Status, string Body)> SaveAsync(object? numbering)
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(Profile())!.AsObject();
            foreach (var (key, value) in System.Text.Json.JsonSerializer.SerializeToNode(numbering ?? new { })!.AsObject())
            {
                body[key] = value?.DeepClone();
            }

            var response = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", body);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        async Task<int[]> NumberingAsync()
        {
            using var body = await store.GetJsonAsync("/api/v1/fiscal/profile");
            var profile = body.Data().GetProperty("profile");
            return [.. new[] { "nfceSeries", "nfceNextNumber", "nfeSeries", "nfeNextNumber" }.Select(name => profile.GetProperty(name).GetInt32())];
        }

        (await SaveAsync(null)).Status.ShouldBe(HttpStatusCode.OK);
        (await NumberingAsync()).ShouldBe([1, 0, 1, 0]);

        (await SaveAsync(new { nfceSeries = 0, nfceNextNumber = 1501, nfeSeries = 3, nfeNextNumber = 42 })).Status.ShouldBe(HttpStatusCode.OK);
        (await SaveAsync(null)).Status.ShouldBe(HttpStatusCode.OK);
        (await NumberingAsync()).ShouldBe([0, 1501, 3, 42]);

        (await SaveAsync(new { nfceSeries = 890 })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SaveAsync(new { nfeNextNumber = -1 })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await NumberingAsync()).ShouldBe([0, 1501, 3, 42]);
    }

    [Fact]
    public async Task Enabling_with_missing_data_saves_disabled_and_is_refused_and_production_needs_no_draft()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var refused = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(cert: null, csc: null));
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var error = await refused.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("message").GetString().ShouldBe("Configuração fiscal incompleta: certificado A1 ausente; CSC ausente");
        }

        using (var after = await store.GetJsonAsync("/api/v1/fiscal/profile"))
        {
            after.Data().GetProperty("profile").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        }

        var production = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(environment: "producao", draft: true));
        production.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var message = await production.ReadJsonAsync();
        message.ErrorBody().GetProperty("message").GetString().ShouldBe("Desative o modo rascunho antes de selecionar produção.");

        var invalid = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", new { enabled = false, draftMode = true, environment = "homologacao", cnpj = "123" });
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Retry_queues_only_a_paid_order_of_an_operational_store()
    {
        var (store, orderId) = await PaidOrderAsync();
        (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{Guid.NewGuid()}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Sem perfil operacional (rascunho): marca e não enfileira.
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(draft: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var draft = await (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).ReadJsonAsync())
        {
            draft.Data().GetProperty("queued").GetBoolean().ShouldBeFalse();
        }

        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(draft: false))).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var queued = await (await store.Admin.PostAsync($"/api/v1/fiscal/orders/{orderId}/retry", null)).ReadJsonAsync())
        {
            queued.Data().GetProperty("queued").GetBoolean().ShouldBeTrue();
        }

        // Já pendente: não repete... mas o retry sempre parte de "rejeitada", como no Nest, então volta a enfileirar.
        await store.SeedAsync(async (db, _) => (await db.FiscalDocuments.AsNoTracking().SingleAsync()).Status.ShouldBe(FiscalStatuses.Pendente));

        var (_, unpaidId) = (store, (await PaidOrderAsync(paid: false)).OrderId);
        var unpaidStore = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var (unpaid, _) = await unpaidStore.PlaceAsync(await unpaidStore.ProductAsync());
        var notPaid = await unpaidStore.Admin.PostAsync($"/api/v1/fiscal/orders/{unpaid}/retry", null);
        notPaid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var notPaidBody = await notPaid.ReadJsonAsync();
        notPaidBody.ErrorBody().GetProperty("message").GetString().ShouldBe("O pedido ainda não está pago.");
        unpaidId.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Cancel_validates_the_reason_the_document_the_window_and_calls_the_provider()
    {
        var (store, orderId) = await PaidOrderAsync();
        var fake = factory.Services.GetRequiredService<FakeFiscalProvider>();
        fake.Cancellations.Clear();
        var url = $"/api/v1/fiscal/orders/{orderId}/cancel";

        (await store.Admin.PostAsJsonAsync(url, new { reason = "curto" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PostAsJsonAsync(url, new { reason = "Motivo bem longo e válido" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await store.SeedAsync(async (db, tenant) =>
        {
            var document = FiscalDocument.CreateFor(tenant, Guid.Parse(orderId), DateTimeOffset.UtcNow);
            document.Request(FiscalDocTypes.Nfce, string.Empty, DateTimeOffset.UtcNow);
            document.Authorize("prov-42", "chave", "1", "1", "proto", "https://d", "https://x", DateTimeOffset.UtcNow);
            db.FiscalDocuments.Add(document);
            await db.SaveChangesAsync();
        });

        fake.Fail = true;
        (await store.Admin.PostAsJsonAsync(url, new { reason = "Pedido cancelado a pedido do cliente" })).StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        fake.Fail = false;

        using (var ok = await (await store.Admin.PostAsJsonAsync(url, new { reason = "Pedido cancelado a pedido do cliente" })).ReadJsonAsync())
        {
            ok.Data().GetProperty("cancelled").GetBoolean().ShouldBeTrue();
        }

        fake.Cancellations.Last().ProviderId.ShouldBe("prov-42");
        await store.SeedAsync(async (db, _) => (await db.FiscalDocuments.AsNoTracking().SingleAsync()).Status.ShouldBe(FiscalStatuses.Cancelada));

        // Já cancelado: não há documento autorizado.
        (await store.Admin.PostAsJsonAsync(url, new { reason = "Pedido cancelado a pedido do cliente" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Cancel_after_the_window_is_refused_without_calling_the_provider()
    {
        var (store, orderId) = await PaidOrderAsync();
        var fake = factory.Services.GetRequiredService<FakeFiscalProvider>();
        fake.Cancellations.Clear();
        await store.SeedAsync(async (db, tenant) =>
        {
            var old = DateTimeOffset.UtcNow.AddMinutes(-31);
            var document = FiscalDocument.CreateFor(tenant, Guid.Parse(orderId), old);
            document.Request(FiscalDocTypes.Nfce, string.Empty, old);
            document.Authorize("prov-old", "chave", "1", "1", "proto", "https://d", "https://x", old);
            db.FiscalDocuments.Add(document);
            await db.SaveChangesAsync();
        });

        var response = await store.Admin.PostAsJsonAsync($"/api/v1/fiscal/orders/{orderId}/cancel", new { reason = "Pedido cancelado a pedido do cliente" });
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var body = await response.ReadJsonAsync();
        body.ErrorBody().GetProperty("message").GetString().ShouldBe("A janela de 30 minutos para cancelamento expirou. Consulte o contador.");
        fake.Cancellations.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_nfe_is_not_cancelled_after_the_order_left_for_delivery()
    {
        var (store, orderId) = await PaidOrderAsync();
        var fake = factory.Services.GetRequiredService<FakeFiscalProvider>();
        fake.Cancellations.Clear();
        async Task MoveAsync(OrderStatus status) => await store.SeedAsync(async (db, _) =>
        {
            db.Entry(await db.Orders.SingleAsync(o => o.Id == new OrderId(Guid.Parse(orderId)))).Property(o => o.Status).CurrentValue = status;
            await db.SaveChangesAsync();
        });
        await store.SeedAsync(async (db, tenant) =>
        {
            var authorized = DateTimeOffset.UtcNow.AddHours(-2);
            var document = FiscalDocument.CreateFor(tenant, Guid.Parse(orderId), authorized);
            document.Request(FiscalDocTypes.Nfe, string.Empty, authorized);
            document.Authorize("prov-nfe", "chave", "1", "1", "proto", "https://d", "https://x", authorized);
            db.FiscalDocuments.Add(document);
            await db.SaveChangesAsync();
        });
        Task<HttpResponseMessage> CancelAsync() => store.Admin.PostAsJsonAsync($"/api/v1/fiscal/orders/{orderId}/cancel", new { reason = "Pedido cancelado a pedido do cliente" });

        foreach (var status in new[] { OrderStatus.EmEntrega, OrderStatus.Entregue })
        {
            await MoveAsync(status);
            var refused = await CancelAsync();
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("saiu para entrega");
        }

        fake.Cancellations.ShouldBeEmpty();

        // Duas horas depois, mas ainda na loja: a janela da NF-e é de 24 horas.
        await MoveAsync(OrderStatus.EmPreparo);
        (await CancelAsync()).StatusCode.ShouldBe(HttpStatusCode.OK);
        fake.Cancellations.Single().ProviderId.ShouldBe("prov-nfe");
    }

    [Fact]
    public async Task Stores_are_isolated_and_plan_and_role_are_enforced()
    {
        var a = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var b = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        (await a.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var other = await b.GetJsonAsync("/api/v1/fiscal/profile"))
        {
            other.Data().GetProperty("profile").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }

        // Pedido e documento de outra loja não existem aqui.
        var (_, foreign) = (b, (await PaidOrderAsync()).OrderId);
        (await b.Admin.PostAsync($"/api/v1/fiscal/orders/{foreign}/retry", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await a.Shopper.GetAsync("/api/v1/fiscal/profile")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await (await a.StaffAsync("caixa")).GetAsync("/api/v1/fiscal/profile")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var pro = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var denied = await pro.Admin.GetAsync("/api/v1/fiscal/profile");
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var error = await denied.ReadJsonAsync();
        error.ErrorBody().GetProperty("code").GetString().ShouldBe("PLAN_UPGRADE_REQUIRED");
        (await pro.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
