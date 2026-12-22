using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Floruna.Application.Fiscal;
using Floruna.Infrastructure;
using Floruna.Infrastructure.Fiscal;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Api.IntegrationTests;

/// <summary>Adaptador do notas.dev contra respostas no formato do OpenAPI deles (sem rede e sem banco).</summary>
public sealed class NotasDevFiscalProviderTests
{
    private const string Cnpj = "12345678000199";
    private const string Key = "35261212345678000199650010000012341000012342";
    private const string NoCompany = """{"ok":true,"empresas":[],"total":0}""";
    private const string CompanyCreated = """{"ok":true,"empresa":{"id":"emp_1","apelido":"floruna-12345678000199","cnpj":null}}""";
    private const string Ok = """{"ok":true}""";
    private const string Authorized = $$"""{"ok":true,"documento":{"id":"doc_9","tipo":"nfce","ambiente":"homologacao","status":"autorizada","serie":1,"numero":1234,"chave":"{{Key}}","protocolo":"135"} }""";

    private static readonly string Certificate = Pfx(Cnpj);

    private static readonly (HttpStatusCode, string)[] Onboarding =
        [(HttpStatusCode.OK, NoCompany), (HttpStatusCode.Created, CompanyCreated), (HttpStatusCode.OK, Ok), (HttpStatusCode.OK, Ok)];

    private static string Pfx(string cnpj)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=FLORES REAIS LTDA:{cnpj}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, "senha"));
    }

    private static FiscalEmitRequest Sale(string? certificate = null, string environment = "homologacao") => new(
        "order:abc", environment, "nfce",
        new FiscalIssuer(Cnpj, "Flores Reais LTDA", "123456789", "simples", new FiscalAddress("Rua das Flores", "100", "", "Centro", "São Paulo", "SP", "01001000"), certificate ?? Certificate, "senha", "CSC-1", "000001"),
        new FiscalOrderPayload("abc", 15_000, 1_000, 13_800, "",
        [
            new FiscalLine("p1", "Buquê de rosas", 1, 10_000, "06031100", "", "0", "5102", "102", "", "un"),
            new FiscalLine("p2", "Vaso", 2, 2_500, "69120000", "", "0", "5102", "102", "", "un"),
        ])
        {
            Origin = "pdv",
            Cashback = 200,
            Payments = [new FiscalPayment("pix", 10_000), new FiscalPayment("cartao_credito", 3_800)],
        });

    private static FiscalEmitRequest Delivery(string city = "São Paulo", string state = "SP", string document = "52998224725", string environment = "producao")
    {
        var sale = Sale(environment: environment);
        return sale with
        {
            DocType = "nfe",
            Order = sale.Order with
            {
                Origin = "online",
                Total = 16_300,
                DeliveryFee = 2_000,
                GiftCardFee = 500,
                Payments = [new FiscalPayment("pix", 16_300)],
                PaidViaGateway = true,
                Buyer = new FiscalBuyer(document, "Maria Compradora", new FiscalAddress("Rua A", "10", "", "Centro", city, state, "01310-100")),
            },
        };
    }

    private static (NotasDevFiscalProvider Provider, Script Http) Create(params (HttpStatusCode Status, string Body)[] replies) => Create(false, replies);

    private static (NotasDevFiscalProvider Provider, Script Http) Create(bool online, params (HttpStatusCode Status, string Body)[] replies)
    {
        var script = new Script(replies);
        return (new NotasDevFiscalProvider(new HttpClient(script), Options.Create(new FiscalProviderOptions { Provider = "notasdev", ProviderToken = "nmcp_x", OnlineOrders = online }), new FiscalEmitterCache()), script);
    }

    [Fact]
    public async Task The_first_sale_registers_the_store_and_the_next_one_only_emits()
    {
        var (provider, http) = Create([.. Onboarding, (HttpStatusCode.Created, Authorized), (HttpStatusCode.Created, Authorized)]);

        var result = (await provider.EmitAsync(Sale(), default)).Value;

        (result.Status, result.Id, result.Chave, result.Numero, result.Serie, result.Protocolo).ShouldBe(("authorized", $"nfce:{Cnpj}:doc_9", Key, "1234", "1", "135"));
        http.Calls.Select(c => (c.Path, c.Company)).ShouldBe(
        [
            ($"GET /v1/empresas?limite=100&busca={Cnpj}", null), ("POST /v1/empresas", null), ("POST /v1/certificado", "emp_1"), ("PUT /v1/emitente", "emp_1"), ("POST /v1/nfce", Cnpj),
        ]);
        http.Calls.ShouldAllBe(c => c.Authorization == "Bearer nmcp_x");
        http.Calls[3].Body.ShouldContain("\"csc_homologacao\":\"CSC-1\"");
        http.Calls[3].Body.ShouldNotContain("\"csc\":");
        http.Calls[4].Key.ShouldBe("order:abc");

        using var sent = JsonDocument.Parse(http.Calls[4].Body);
        var note = sent.RootElement;
        note.GetProperty("ambiente").GetString().ShouldBe("homologacao");
        note.GetProperty("presenca").GetInt32().ShouldBe(1);
        var items = note.GetProperty("itens").EnumerateArray().ToList();
        items[0].GetProperty("icms").GetProperty("CSOSN").GetString().ShouldBe("102");
        items.Sum(i => i.GetProperty("desconto").GetDecimal()).ShouldBe(10m);
        // A nota só passa se itens menos descontos = pagamentos (o cashback entra como pagamento).
        var total = items.Sum(i => (i.GetProperty("valor_unitario").GetDecimal() * i.GetProperty("quantidade").GetInt32()) - i.GetProperty("desconto").GetDecimal());
        var payments = note.GetProperty("pagamentos").EnumerateArray().ToList();
        payments.Sum(p => p.GetProperty("valor").GetDecimal()).ShouldBe(total);
        payments.Select(p => p.GetProperty("forma").GetString()).ShouldBe(["pix_estatico", "cartao_credito", "cashback"]);

        await provider.EmitAsync(Sale(), default);
        http.Calls.Count.ShouldBe(6);
    }

    [Fact]
    public async Task Production_is_only_sent_when_the_store_chose_it()
    {
        var (provider, http) = Create([.. Onboarding, (HttpStatusCode.Created, Authorized)]);

        await provider.EmitAsync(Sale(environment: "producao"), default);

        http.Calls[^1].Body.ShouldContain("\"ambiente\":\"producao\"");
        http.Calls[3].Body.ShouldContain("\"csc\":\"CSC-1\"");
    }

    [Fact]
    public async Task The_numbering_continues_from_the_previous_system_only_in_production()
    {
        var numbering = new Floruna.Domain.Fiscal.FiscalNumbering(2, 1501, 1, 0);
        var sale = Sale(environment: "producao");
        var (provider, http) = Create([.. Onboarding, (HttpStatusCode.Created, Authorized)]);
        await provider.EmitAsync(sale with { Issuer = sale.Issuer with { Numbering = numbering } }, default);
        // A NF-e ficou sem número: não vai, e o provedor numera sozinho.
        http.Calls[3].Body.ShouldContain("\"series\":[{\"modelo\":\"nfce\",\"ambiente\":\"producao\",\"serie\":2,\"proximo\":1501,\"padrao\":true}]");

        var test = Sale();
        var (homologation, calls) = Create([.. Onboarding, (HttpStatusCode.Created, Authorized)]);
        await homologation.EmitAsync(test with { Issuer = test.Issuer with { Numbering = numbering } }, default);
        calls.Calls[3].Body.ShouldNotContain("series");
    }

    [Fact]
    public async Task A_company_left_halfway_is_reused_instead_of_creating_another()
    {
        var (provider, http) = Create(
            (HttpStatusCode.OK, $$"""{"empresas":[{"id":"emp_7","apelido":"floruna-{{Cnpj}}","cnpj":null}]}"""), (HttpStatusCode.OK, Ok), (HttpStatusCode.OK, Ok), (HttpStatusCode.Created, Authorized));

        (await provider.EmitAsync(Sale(), default)).Value.Status.ShouldBe("authorized");

        http.Calls.ShouldNotContain(c => c.Path == "POST /v1/empresas");
        http.Calls[1].Company.ShouldBe("emp_7");
    }

    [Fact]
    public async Task What_cannot_be_issued_yet_is_refused_with_the_reason_before_any_call()
    {
        var (provider, http) = Create();
        var sale = Sale();

        (await provider.EmitAsync(Sale(Pfx("99999999000191")), default)).Value.Message.ShouldContain("outro CNPJ");
        (await provider.EmitAsync(sale with { Order = sale.Order with { Origin = "online" } }, default)).Value.Message.ShouldContain("Pedido online");
        (await provider.EmitAsync(sale with { DocType = "nfe" }, default)).Value.Message.ShouldContain("NF-e");
        (await provider.EmitAsync(sale with { Issuer = sale.Issuer with { Regime = "normal" } }, default)).Value.Message.ShouldContain("Simples Nacional");
        http.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_online_delivery_becomes_an_nfe_to_the_buyer_and_closes_with_the_total()
    {
        var (provider, http) = Create(true, [.. Onboarding, (HttpStatusCode.Created, Authorized)]);

        (await provider.EmitAsync(Delivery(), default)).Value.Id.ShouldBe($"nfe:{Cnpj}:doc_9");

        http.Calls[^1].Path.ShouldBe("POST /v1/nfe");
        using var sent = JsonDocument.Parse(http.Calls[^1].Body);
        var note = sent.RootElement;
        note.GetProperty("presenca").GetInt32().ShouldBe(2);
        var recipient = note.GetProperty("destinatario");
        recipient.GetProperty("cpf").GetString().ShouldBe("52998224725");
        recipient.TryGetProperty("cnpj", out _).ShouldBeFalse();
        recipient.GetProperty("nome").GetString().ShouldBe("Maria Compradora");
        var address = recipient.GetProperty("endereco");
        address.GetProperty("codigo_municipio").GetString().ShouldBe("3550308");
        address.GetProperty("cep").GetString().ShouldBe("01310100");

        decimal Sum(string name) => note.GetProperty("itens").EnumerateArray().Sum(i => i.TryGetProperty(name, out var v) ? v.GetDecimal() : 0);
        (Sum("frete"), Sum("outras_despesas"), Sum("desconto")).ShouldBe((20m, 5m, 10m));
        var payments = note.GetProperty("pagamentos").EnumerateArray().ToList();
        payments.Sum(p => p.GetProperty("valor").GetDecimal()).ShouldBe(150m + 20m + 5m - 10m);
        payments[0].GetProperty("forma").GetString().ShouldBe("pix");
    }

    [Fact]
    public async Task Outside_production_the_buyer_name_is_replaced()
    {
        var (provider, http) = Create(true, [.. Onboarding, (HttpStatusCode.Created, Authorized)]);

        await provider.EmitAsync(Delivery(environment: "homologacao"), default);

        http.Calls[^1].Body.ShouldNotContain("Maria Compradora");
        http.Calls[^1].Body.ShouldContain("SEM VALOR FISCAL");
    }

    [Fact]
    public async Task An_online_order_without_a_confirmed_rule_is_refused_with_the_reason_before_any_call()
    {
        var (provider, http) = Create(true);
        async Task<string> ReasonAsync(FiscalEmitRequest request) => (await provider.EmitAsync(request, default)).Value.Message;
        var delivery = Delivery();

        (await ReasonAsync(Delivery("Rio de Janeiro", "RJ"))).ShouldContain("outro estado");
        (await ReasonAsync(Delivery("Cidade Inventada"))).ShouldContain("Cidade Inventada/SP");
        (await ReasonAsync(Delivery(document: ""))).ShouldContain("CPF ou CNPJ");
        (await ReasonAsync(delivery with { Order = delivery.Order with { Buyer = delivery.Order.Buyer! with { Address = null } } })).ShouldContain("retirada");
        http.Calls.ShouldBeEmpty();

        var (off, offHttp) = Create();
        (await off.EmitAsync(delivery, default)).Value.Message.ShouldContain("Pedido online");
        offHttp.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("São Paulo", "SP", "3550308")]
    [InlineData("  sao paulo ", "sp", "3550308")]
    [InlineData("SANTA BARBARA D OESTE", "SP", "3545803")]
    [InlineData("Bom Jesus", "PB", "2502201")] // o mesmo nome existe em outros estados
    [InlineData("São Paulo", "RJ", null)]
    public void The_city_code_is_found_by_name_and_state(string city, string state, string? expected) => IbgeCities.CodeOf(city, state).ShouldBe(expected);

    [Fact]
    public async Task A_pending_note_is_asked_about_and_never_emitted_again()
    {
        var (provider, http) = Create(
            [.. Onboarding, (HttpStatusCode.Conflict, """{"error":"emissao_em_andamento","documento":{"id":"doc_9","status":"pendente"}}"""), (HttpStatusCode.OK, Authorized)]);

        var first = (await provider.EmitAsync(Sale(), default)).Value;
        first.Status.ShouldBe("processing");

        (await provider.EmitAsync(Sale() with { PendingProviderId = first.Id }, default)).Value.Status.ShouldBe("authorized");
        (http.Calls[^1].Path, http.Calls[^1].Company).ShouldBe(("GET /v1/nfce/doc_9", Cnpj));
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"error":"documento_rejeitado","detail":"NCM inexistente","documento":{"id":"d","status":"rejeitada","motivo":"NCM inexistente"}}""", "NCM inexistente")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"argumentos_invalidos","detail":"itens.0.cfop"}""", "itens.0.cfop")]
    [InlineData(HttpStatusCode.Conflict, """{"error":"csc_ausente","detail":"Cadastre o CSC"}""", "Cadastre o CSC")]
    public async Task Bad_data_is_a_final_rejection_with_the_reason(HttpStatusCode status, string body, string reason)
    {
        var (provider, _) = Create([.. Onboarding, (status, body)]);

        var result = (await provider.EmitAsync(Sale(), default)).Value;

        (result.Status, result.Message).ShouldBe(("rejected", reason));
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "{}")]
    [InlineData(HttpStatusCode.Forbidden, "{}")]
    [InlineData(HttpStatusCode.Conflict, """{"error":"emissao_em_andamento"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"error":"emissor_indisponivel"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")] // 200 sem JSON não prova nada
    public async Task Platform_and_network_problems_are_failures_the_queue_repeats(HttpStatusCode status, string body)
    {
        var (provider, _) = Create([.. Onboarding, (status, body)]);

        var result = await provider.EmitAsync(Sale(), default);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Upstream);
    }

    [Fact]
    public async Task Cancelling_and_downloading_use_the_type_and_company_kept_in_the_id()
    {
        var (provider, http) = Create(
            (HttpStatusCode.OK, """{"ok":true,"documento":{"id":"doc_9","status":"cancelada"}}"""), (HttpStatusCode.UnprocessableEntity, """{"error":"cancelamento_recusado","detail":"Fora do prazo"}"""),
            (HttpStatusCode.OK, "<nfeProc/>"), (HttpStatusCode.OK, "%PDF"), (HttpStatusCode.NotFound, "{}"));
        var id = $"nfce:{Cnpj}:doc_9";

        (await provider.CancelAsync(id, "Venda cancelada no ato", default)).IsSuccess.ShouldBeTrue();
        (await provider.CancelAsync(id, "Venda cancelada no ato", default)).Error.Message.ShouldBe("Fora do prazo");
        (await provider.GetXmlAsync(id, default)).Value.ShouldBe("<nfeProc/>");
        (await provider.GetDanfeAsync(id, default)).Value.Length.ShouldBe(4);
        (await provider.GetDanfeAsync(id, default)).IsFailure.ShouldBeTrue();
        (await provider.GetXmlAsync("98765", default)).IsFailure.ShouldBeTrue(); // id de outro provedor

        http.Calls.Select(c => c.Path).ShouldBe(["POST /v1/nfce/doc_9/cancelar", "POST /v1/nfce/doc_9/cancelar", "GET /v1/nfce/doc_9/xml", "GET /v1/nfce/doc_9/pdf", "GET /v1/nfce/doc_9/pdf"]);
        http.Calls.ShouldAllBe(c => c.Company == Cnpj);
    }

    [Fact]
    public async Task Credits_are_checked_and_only_a_low_or_unknown_balance_is_logged()
    {
        static string Balance(int notes) => $$"""{"notas_disponiveis":{{notes}},"saldo_centavos":0,"preco_nota_centavos":10,"ambiente":"producao"}""";
        var (provider, http) = Create((HttpStatusCode.OK, Balance(100)), (HttpStatusCode.OK, Balance(99)), (HttpStatusCode.OK, Balance(0)), (HttpStatusCode.InternalServerError, "{}"));
        var log = new RecordingLogger();
        using var job = new FiscalCreditsJob(null!, TimeProvider.System, Options.Create(new BackgroundJobsOptions()), Options.Create(new FiscalProviderOptions()), log);

        for (var i = 0; i < 4; i++)
        {
            await job.CheckAsync(provider, default);
        }

        http.Calls.ShouldAllBe(c => c.Path == "GET /v1/saldo");
        log.Levels.ShouldBe([LogLevel.Warning, LogLevel.Error, LogLevel.Warning]);
    }

    private sealed class RecordingLogger : ILogger<FiscalCreditsJob>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    [Fact]
    public async Task The_cancellation_xml_comes_from_the_registered_event()
    {
        var (provider, http) = Create(
            (HttpStatusCode.OK, """{"ok":true,"eventos":[{"id":1,"tipo":"carta_correcao","status":"registrado"},{"id":2,"tipo":"cancelamento","status":"recusado"},{"id":3,"tipo":"cancelamento","status":"registrado"}]}"""),
            (HttpStatusCode.OK, "<procEventoNFe/>"),
            (HttpStatusCode.OK, """{"ok":true,"eventos":[{"id":2,"tipo":"cancelamento","status":"recusado"}]}"""));
        var id = $"nfe:{Cnpj}:doc_9";

        (await provider.GetCancellationXmlAsync(id, default)).Value.ShouldBe("<procEventoNFe/>");
        (await provider.GetCancellationXmlAsync(id, default)).IsFailure.ShouldBeTrue();

        http.Calls.Select(c => (c.Path, c.Company)).ShouldBe([("GET /v1/nfe/doc_9/eventos", Cnpj), ("GET /v1/nfe/doc_9/eventos/3/xml", Cnpj), ("GET /v1/nfe/doc_9/eventos", Cnpj)]);
    }

    [Theory]
    [InlineData(100, new long[] { 1, 1, 1 }, new long[] { 33, 33, 34 })]
    [InlineData(1, new long[] { 5_000, 5_000 }, new long[] { 0, 1 })]
    [InlineData(0, new long[] { 5_000 }, new long[] { 0 })]
    public void A_discount_is_split_without_losing_a_cent(long amount, long[] weights, long[] expected) =>
        NotasDevFiscalProvider.Prorate(amount, weights).ShouldBe(expected);

    private sealed record Call(string Path, string? Authorization, string? Company, string? Key, string Body);

    private sealed class Script((HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var reply = replies[Calls.Count];
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            Calls.Add(new Call(
                $"{request.Method} {request.RequestUri!.PathAndQuery}", request.Headers.Authorization?.ToString(), Header("X-Empresa-Id"), Header("Idempotency-Key"),
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(reply.Status) { Content = new StringContent(reply.Body) };
        }
    }
}
