using System.Text.Json;
using Floruna.Application.Fiscal;
using Floruna.Infrastructure.Fiscal;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace Floruna.Api.IntegrationTests;

/// <summary>Só roda com a pasta de credenciais em <c>FLORUNA_HOMOLOGACAO_DIR</c>; sem ela (CI, dia a dia) é pulado.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class HomologacaoFactAttribute : FactAttribute
{
    public const string Variable = "FLORUNA_HOMOLOGACAO_DIR";

    public HomologacaoFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Homologação real: defina {Variable} (docs/plano-fiscal.md, etapa 1).";
        }
    }
}

/// <summary>
/// Roteiro de homologação: o adaptador contra o notas.dev DE VERDADE, sempre no ambiente de homologação (nota sem valor fiscal). Envia o
/// certificado da loja ao provedor. Nunca imprime segredo.
/// </summary>
public sealed class NotasDevHomologacaoTests(ITestOutputHelper output)
{
    private const string Reason = "Teste de homologacao do sistema";

    [HomologacaoFact]
    public async Task Counter_sale_is_issued_once_downloaded_and_cancelled() => await RoundTripAsync("nfce");

    [HomologacaoFact]
    public async Task Online_delivery_is_issued_once_downloaded_and_cancelled() => await RoundTripAsync("nfe");

    [HomologacaoFact]
    public async Task A_wrong_ncm_is_refused_with_a_reason_a_person_understands()
    {
        var (provider, issuer) = Load();
        var sale = Sale("nfce", issuer);
        var refused = await provider.EmitAsync(sale with { Order = sale.Order with { Items = [sale.Order.Items[0] with { Ncm = "99999999" }] } }, default);

        refused.IsSuccess.ShouldBeTrue(refused.IsFailure ? refused.Error.Message : null);
        output.WriteLine($"Recusa: {refused.Value.Status}: {refused.Value.Message}");
        refused.Value.Status.ShouldBe("rejected");
        refused.Value.Message.ShouldContain("NCM", Case.Insensitive); // recusa por outro motivo (certificado, cadastro) não conta
    }

    private async Task RoundTripAsync(string type)
    {
        var (provider, issuer) = Load();
        var sale = Sale(type, issuer);

        var note = await EmitAsync(provider, sale);
        output.WriteLine($"{type}: série {note.Serie}, número {note.Numero}, chave {note.Chave}");
        note.Chave.Length.ShouldBe(44);

        // Mesma chave de idempotência: a mesma nota, nunca outra.
        (await EmitAsync(provider, sale)).Chave.ShouldBe(note.Chave);

        var xml = (await provider.GetXmlAsync(note.Id, default)).Value;
        xml.ShouldContain(note.Chave);
        xml.ShouldContain("<tpAmb>2</tpAmb>"); // homologação
        output.WriteLine($"Emitente no XML (conferir o endereço com o da loja): {Between(xml, "<enderEmit>", "</enderEmit>")}");

        var pdf = (await provider.GetDanfeAsync(note.Id, default)).Value;
        System.Text.Encoding.ASCII.GetString(pdf, 0, 4).ShouldBe("%PDF");

        var cancelled = await provider.CancelAsync(note.Id, Reason, default);
        cancelled.IsSuccess.ShouldBeTrue(cancelled.IsFailure ? cancelled.Error.Message : null);
        (await provider.GetCancellationXmlAsync(note.Id, default)).Value.ShouldContain(note.Chave);
    }

    /// <summary>Emite e, se a SEFAZ demorar, pergunta pela mesma nota por até um minuto.</summary>
    private static async Task<FiscalEmitResult> EmitAsync(NotasDevFiscalProvider provider, FiscalEmitRequest request)
    {
        for (var attempt = 0; ; attempt++)
        {
            var emitted = await provider.EmitAsync(request, default);
            emitted.IsSuccess.ShouldBeTrue(emitted.IsFailure ? emitted.Error.Message : null);
            if (emitted.Value.Status != "processing" || attempt == 12)
            {
                emitted.Value.Status.ShouldBe("authorized", emitted.Value.Message);
                return emitted.Value;
            }

            request = request with { PendingProviderId = emitted.Value.Id };
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, StringComparison.Ordinal);
        return from >= 0 && to > from ? text[(from + start.Length)..to] : "(não encontrado)";
    }

    private static (NotasDevFiscalProvider Provider, FiscalIssuer Issuer) Load()
    {
        var folder = Environment.GetEnvironmentVariable(HomologacaoFactAttribute.Variable)!;
        string Read(string file) => File.ReadAllText(Path.Combine(folder, file)).Trim();
        using var store = JsonDocument.Parse(Read("loja.json"));
        string Field(string name) => store.RootElement.GetProperty(name).GetString()!;

        var issuer = new FiscalIssuer(
            Field("cnpj"), Field("razaoSocial"), Field("inscricaoEstadual"), Field("regime"),
            new FiscalAddress(Field("rua"), Field("numero"), string.Empty, Field("bairro"), Field("cidade"), Field("uf"), Field("cep")),
            Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, "certificado.pfx"))), Read("certificado.senha"), Read("csc-homologacao.token"), Field("cscId"));
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        return (
            new NotasDevFiscalProvider(http, Options.Create(new FiscalProviderOptions { Provider = NotasDevFiscalProvider.Name, ProviderToken = Read("notasdev.token"), OnlineOrders = true }), new FiscalEmitterCache()),
            issuer);
    }

    /// <summary>Venda com desconto, cashback e dois itens; a entrega soma frete e taxa. Vai sempre em homologação.</summary>
    private static FiscalEmitRequest Sale(string type, FiscalIssuer issuer)
    {
        var id = $"homologacao-{Guid.NewGuid():N}";
        var online = type == "nfe";
        return new FiscalEmitRequest(
            $"order:{id}", "homologacao", type, issuer,
            new FiscalOrderPayload(id, 15_000, 1_000, online ? 16_300 : 13_800, string.Empty,
            [
                new FiscalLine("p1", "Buque de rosas", 1, 10_000, "06031100", string.Empty, "0", "5102", "102", string.Empty, "un"),
                new FiscalLine("p2", "Vaso", 2, 2_500, "69120000", string.Empty, "0", "5102", "102", string.Empty, "un"),
            ])
            {
                Origin = online ? "online" : "pdv",
                Cashback = 200,
                DeliveryFee = online ? 2_000 : 0,
                GiftCardFee = online ? 500 : 0,
                PaidViaGateway = online,
                Payments = online ? [new FiscalPayment("pix", 16_300)] : [new FiscalPayment("pix", 10_000), new FiscalPayment("cartao_credito", 3_800)],
                Buyer = online ? new FiscalBuyer("52998224725", "Comprador de Teste", issuer.Address) : null,
            });
    }
}
