using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Api.IntegrationTests;

/// <summary>Tributação do produto (NCM, CFOP...), prontidão fiscal que conta produtos incompletos e "emitir nota" no balcão.</summary>
[Collection(ApiCollection.Name)]
public sealed class FiscalProductAndPdvTests(FlorunaApiFactory factory) : IDisposable
{
    private readonly List<StoreKit> _stores = [];

    /// <summary>Emissões pedidas aqui ficam na outbox: marcadas como processadas para não vazarem para outras classes.</summary>
    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.SeedAsync((db, _) => db.Database.ExecuteSqlRawAsync(
                "UPDATE outbox_messages SET state = 'Processed', locked_until = NULL WHERE tenant_id = {0} AND state <> 'Processed'", store.TenantId)).GetAwaiter().GetResult();
        }
    }

    private static object Profile(bool pdvDefault = false) => new
    {
        enabled = true,
        draftMode = false,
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
        pdvFiscalDefault = pdvDefault,
        street = "Rua das Flores",
        number = "100",
        neighborhood = "Centro",
        city = "São Paulo",
        state = "SP",
        zipCode = "01001000",
    };

    private async Task<StoreKit> StoreAsync()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        _stores.Add(store);
        return store;
    }

    [Fact]
    public async Task Product_keeps_its_tax_fields_validates_them_and_a_partial_update_changes_only_what_was_sent()
    {
        var store = await StoreAsync();
        var id = await store.TaxedProductAsync();

        // PUT parcial: só o CST muda; o resto da tributação (preenchida pelo helper) continua.
        var updated = await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { cst = "00" });
        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var body = await updated.ReadJsonAsync())
        {
            var product = body.Data().GetProperty("product");
            product.GetProperty("ncm").GetString().ShouldBe("06031900");
            product.GetProperty("origem").GetString().ShouldBe("0");
            product.GetProperty("cfop").GetString().ShouldBe("5102");
            product.GetProperty("csosn").GetString().ShouldBe("102");
            product.GetProperty("cst").GetString().ShouldBe("00");
            product.GetProperty("cest").GetString().ShouldBe(string.Empty);
            product.GetProperty("unidade").GetString().ShouldBe("un");
        }

        foreach (var invalid in new object[] { new { ncm = "0603" }, new { cfop = "51020" }, new { origem = "9" }, new { csosn = "1A2" }, new { cest = "12" }, new { unidade = "CAIXINHA" } })
        {
            (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", invalid)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, invalid.ToString());
        }
    }

    [Fact]
    public async Task Active_products_without_complete_taxation_block_enabling_the_profile_like_the_nest()
    {
        var store = await StoreAsync();
        await store.ProductAsync(); // ativo, sem tributação
        await store.TaxedProductAsync();

        var refused = await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile());
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("1 produto(s) ativo(s) sem tributação completa");

        using var profile = await store.GetJsonAsync("/api/v1/fiscal/profile");
        profile.Data().GetProperty("readiness").EnumerateArray().Select(r => r.GetString()).ShouldContain("1 produto(s) ativo(s) sem tributação completa");
    }

    [Fact]
    public async Task Counter_sale_asks_for_the_invoice_when_requested_or_by_the_profile_default()
    {
        var store = await StoreAsync();
        var productId = await store.TaxedProductAsync(stock: 20);
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile())).StatusCode.ShouldBe(HttpStatusCode.OK);

        async Task<string> SellAsync(object extra)
        {
            var body = new Dictionary<string, object?>
            {
                ["items"] = new[] { new { productId, quantity = 1 } },
                ["payments"] = new[] { new { method = "pix", amount = 10_000 } },
            };
            foreach (var property in extra.GetType().GetProperties())
            {
                body[property.Name] = property.GetValue(extra);
            }

            var sale = await store.Admin.PostAsJsonAsync("/api/v1/orders/pos", body);
            sale.StatusCode.ShouldBe(HttpStatusCode.Created, await sale.Content.ReadAsStringAsync());
            using var json = await sale.ReadJsonAsync();
            return json.Data().GetProperty("order").GetProperty("id").GetString()!;
        }

        async Task<FiscalDocument?> DocumentAsync(string orderId)
        {
            FiscalDocument? document = null;
            await store.SeedAsync(async (db, _) => document = await db.FiscalDocuments.AsNoTracking().SingleOrDefaultAsync(d => d.OrderId == Guid.Parse(orderId)));
            return document;
        }

        // Sem pedido e sem padrão: venda sem nota.
        (await DocumentAsync(await SellAsync(new { }))).ShouldBeNull();

        // Com CNPJ do comprador: NF-e na fila, na mesma transação da venda.
        var withCnpj = await DocumentAsync(await SellAsync(new { fiscal = true, buyerCnpj = "11222333000181" }));
        withCnpj.ShouldNotBeNull();
        withCnpj.Status.ShouldBe(FiscalStatuses.Pendente);
        withCnpj.DocType.ShouldBe(FiscalDocTypes.Nfe);
        withCnpj.BuyerCnpj.ShouldBe("11222333000181");

        (await store.Admin.PostAsJsonAsync("/api/v1/orders/pos", new
        {
            items = new[] { new { productId, quantity = 1 } },
            payments = new[] { new { method = "pix", amount = 10_000 } },
            buyerCnpj = "123",
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Padrão do perfil liga a nota; o pedido explícito da venda manda mais que o padrão.
        (await store.Admin.PutAsJsonAsync("/api/v1/fiscal/profile", Profile(pdvDefault: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DocumentAsync(await SellAsync(new { }))).ShouldNotBeNull().DocType.ShouldBe(FiscalDocTypes.Nfce);
        (await DocumentAsync(await SellAsync(new { fiscal = false }))).ShouldBeNull();
    }
}
