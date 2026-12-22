using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Floruna.Application.Fiscal;
using Floruna.Infrastructure.Fiscal;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;

namespace Floruna.Api.IntegrationTests;

/// <summary>Adaptador da DotCompany contra respostas no formato da documentação deles (sem rede e sem banco).</summary>
public sealed class DotCompanyFiscalProviderTests
{
    private const string Cnpj = "12345678000199";
    private const string Key = "35260912345678000199650010000012341000012342";
    private const string Registered = """{"cnpj":"12345678000199","api_emitter_id":1,"ambiente":2,"criado":true}""";
    private const string Authorized = $$"""{"success":true,"autorizada":true,"pendente":false,"nota_id":98765,"numero":"1234","serie":"1","chave_acesso":"{{Key}}","protocolo":"135","danfe_url":"/api/v1/nfe/danfe?nota_id=98765","qr_code":"https://sefaz.test/qr","links":{"pdf":"https://app.test/n.pdf","xml":null} }""";
    private const string Pending = """{"success":false,"autorizada":false,"pendente":true,"nota_id":98765,"status":"PROCESSANDO","erro":null}""";

    private static readonly string Certificate = Pfx(Cnpj);

    private static string Pfx(string cnpj)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=FLORES REAIS LTDA:{cnpj}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, "senha"));
    }

    private static FiscalEmitRequest Sale(string? certificate = null) => new(
        "order:abc", "homologacao", "nfce",
        new FiscalIssuer(Cnpj, "Flores Reais LTDA", "123456789", "simples", new FiscalAddress("Rua das Flores", "100", "", "Centro", "São Paulo", "SP", "01001000"), certificate ?? Certificate, "senha", "CSC-1", "000001"),
        new FiscalOrderPayload("abc", 12_990, 990, 12_000, "", [new FiscalLine("p1", "Buquê de rosas", 1, 12_990, "06031100", "", "0", "5102", "102", "", "un")])
        {
            Origin = "pdv",
            Payments = [new FiscalPayment("pix", 10_000), new FiscalPayment("dinheiro", 2_000)],
        });

    private static (DotCompanyFiscalProvider Provider, Script Http) Create(params (HttpStatusCode Status, string Body, string? Code)[] replies)
    {
        var script = new Script(replies);
        return (new DotCompanyFiscalProvider(new HttpClient(script), Options.Create(new FiscalProviderOptions { Provider = "dotcompany", ProviderToken = "dc_test_1.x" }), new DotCompanyEmitterCache()), script);
    }

    [Fact]
    public async Task The_first_sale_registers_the_store_and_the_next_one_only_emits()
    {
        var (provider, http) = Create((HttpStatusCode.Created, Registered, null), (HttpStatusCode.OK, "{}", null), (HttpStatusCode.OK, Authorized, null), (HttpStatusCode.OK, Authorized, null));

        var result = (await provider.EmitAsync(Sale(), default)).Value;

        (result.Status, result.Id, result.Chave, result.Numero, result.Serie).ShouldBe(("authorized", "98765", Key, "1234", "1"));
        result.DanfeUrl.ShouldBe("https://app.test/n.pdf");
        http.Calls.Select(c => c.Path).ShouldBe(["POST /api/v1/emitters", $"PUT /api/v1/emitters/{Cnpj}/fiscal-profile?ref_type=cnpj", "POST /api/v1/nfce"]);
        http.Calls.ShouldAllBe(c => c.Authorization == "Bearer dc_test_1.x");
        http.Calls[2].Key.ShouldBe("order:abc");

        using var sent = JsonDocument.Parse(http.Calls[2].Body);
        var coupon = sent.RootElement;
        coupon.GetProperty("referencia").GetString().ShouldBe("abc");
        coupon.GetProperty("emitter_cnpj").GetString().ShouldBe(Cnpj);
        coupon.GetProperty("desconto_total").GetDecimal().ShouldBe(9.90m);
        var item = coupon.GetProperty("itens")[0];
        item.GetProperty("valor_unitario").GetDecimal().ShouldBe(129.90m);
        item.GetProperty("csosn").GetString().ShouldBe("102");
        item.TryGetProperty("cst_icms", out _).ShouldBeFalse();
        coupon.GetProperty("pagamentos").EnumerateArray().Select(p => (p.GetProperty("forma").GetString(), p.GetProperty("valor").GetDecimal())).ShouldBe([("pix_estatico", 100m), ("dinheiro", 20m)]);

        await provider.EmitAsync(Sale(), default);
        http.Calls.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_certificate_from_another_company_is_refused_before_any_call()
    {
        var (provider, http) = Create();

        var result = (await provider.EmitAsync(Sale(Pfx("99999999000191")), default)).Value;

        result.Status.ShouldBe("rejected");
        result.Message.ShouldContain("outro CNPJ");
        http.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Online_orders_and_buyers_with_cnpj_are_refused_with_the_reason_instead_of_a_wrong_coupon()
    {
        var (provider, http) = Create();
        var sale = Sale();

        (await provider.EmitAsync(sale with { Order = sale.Order with { Origin = "online" } }, default)).Value.Message.ShouldContain("Pedido online");
        (await provider.EmitAsync(sale with { DocType = "nfe" }, default)).Value.Status.ShouldBe("rejected");
        http.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_pending_note_is_asked_about_and_never_emitted_again()
    {
        var (provider, http) = Create(
            (HttpStatusCode.Created, Registered, null), (HttpStatusCode.OK, "{}", null), (HttpStatusCode.OK, Pending, null),
            (HttpStatusCode.OK, $$"""{"success":true,"autorizada":true,"nota_id":98765,"chave_acesso":"{{Key}}","protocolo":"135"}""", null));

        var first = (await provider.EmitAsync(Sale(), default)).Value;
        (first.Status, first.Id).ShouldBe(("processing", "98765"));

        var second = (await provider.EmitAsync(Sale() with { PendingProviderId = first.Id }, default)).Value;
        (second.Status, second.Numero, second.Serie).ShouldBe(("authorized", "1234", "1")); // número e série saem da chave de acesso
        http.Calls[^1].Path.ShouldBe("POST /api/v1/nfce/contingencia/retransmitir");
    }

    [Fact]
    public async Task A_stuck_key_looks_the_note_up_by_order()
    {
        var (provider, http) = Create(
            (HttpStatusCode.Created, Registered, null), (HttpStatusCode.OK, "{}", null), (HttpStatusCode.Conflict, "{}", "IDEMPOTENCY_KEY_ORPHANED"),
            (HttpStatusCode.OK, """{"documentos":[{"documento_id":555,"situacao":"erro"}]}""", null));

        var result = (await provider.EmitAsync(Sale(), default)).Value;

        (result.Status, result.Id).ShouldBe(("processing", "555"));
        http.Calls[^1].Path.ShouldContain("referencia=abc");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":false,"autorizada":false,"pendente":false,"erro":{"mensagem":"NCM inexistente"}}""", "NCM inexistente")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"success":false,"error":"Pagamento não fecha"}""", "Pagamento não fecha")]
    public async Task Bad_data_is_a_final_rejection_with_the_reason(HttpStatusCode status, string body, string reason)
    {
        var (provider, _) = Create((HttpStatusCode.Created, Registered, null), (HttpStatusCode.OK, "{}", null), (status, body, null));

        var result = (await provider.EmitAsync(Sale(), default)).Value;

        (result.Status, result.Message).ShouldBe(("rejected", reason));
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)] // 200 sem JSON não prova nada
    public async Task Platform_and_network_problems_are_failures_the_queue_repeats(HttpStatusCode status)
    {
        var (provider, _) = Create((HttpStatusCode.Created, Registered, null), (HttpStatusCode.OK, "{}", null), (status, "<html>", null));

        var result = await provider.EmitAsync(Sale(), default);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Upstream);
    }

    [Fact]
    public async Task The_xml_is_downloaded_by_note()
    {
        var (provider, http) = Create((HttpStatusCode.OK, """{"nota_id":98765,"xml":"<nfeProc/>"}""", null), (HttpStatusCode.TooManyRequests, "{}", null));

        (await provider.GetXmlAsync("98765", default)).Value.ShouldBe("<nfeProc/>");
        http.Calls[0].Path.ShouldBe("GET /api/v1/nfe/xml?nota_id=98765");
        (await provider.GetXmlAsync("98765", default)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_sends_the_note_and_the_reason()
    {
        var (provider, http) = Create((HttpStatusCode.OK, """{"success":true}""", null), (HttpStatusCode.OK, """{"success":false,"message":"Fora do prazo"}""", null));

        (await provider.CancelAsync("98765", "Venda cancelada no ato", default)).IsSuccess.ShouldBeTrue();
        http.Calls[0].Path.ShouldBe("POST /api/v1/nfe/cancelar");
        http.Calls[0].Body.ShouldContain("\"nota_id\":98765");

        (await provider.CancelAsync("98765", "Venda cancelada no ato", default)).Error.Message.ShouldBe("Fora do prazo");
    }

    private sealed record Call(string Path, string? Authorization, string? Key, string Body);

    private sealed class Script((HttpStatusCode Status, string Body, string? Code)[] replies) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var reply = replies[Calls.Count];
            Calls.Add(new Call(
                $"{request.Method} {request.RequestUri!.PathAndQuery}", request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            var response = new HttpResponseMessage(reply.Status) { Content = new StringContent(reply.Body) };
            if (reply.Code is not null)
            {
                response.Headers.Add("X-Error-Code", reply.Code);
            }

            return response;
        }
    }
}
