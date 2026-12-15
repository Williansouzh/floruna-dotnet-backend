using System.Net;
using System.Text;
using Floruna.Application.Shipping;
using Floruna.Infrastructure.Shipping;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Floruna.Api.IntegrationTests;

/// <summary>O cliente real contra respostas simuladas: formatos que o fake dos outros testes não exercita.</summary>
public sealed class MelhorEnvioClientHttpTests
{
    [Fact]
    public async Task Checkout_204_sem_corpo_conta_como_pagamento_aceito()
    {
        var client = ClientReturning(HttpStatusCode.NoContent, string.Empty);

        var result = await client.CheckoutAsync("token", "ord-1", CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Checkout_200_com_compra_paga_conta_como_pagamento_aceito()
    {
        var client = ClientReturning(HttpStatusCode.OK, """{"purchase":{"status":"paid"}}""");

        (await client.CheckoutAsync("token", "ord-1", CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Checkout_200_com_compra_pendente_e_recusado()
    {
        var client = ClientReturning(HttpStatusCode.OK, """{"purchase":{"status":"pending"}}""");

        var result = await client.CheckoutAsync("token", "ord-1", CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("MELHOR_ENVIO_REJECTED");
    }

    [Fact]
    public async Task Resposta_que_nao_e_json_continua_sendo_indisponibilidade()
    {
        var client = ClientReturning(HttpStatusCode.OK, "<html>erro</html>");

        var result = await client.CheckoutAsync("token", "ord-1", CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("MELHOR_ENVIO_UNAVAILABLE");
    }

    private static MelhorEnvioClient ClientReturning(HttpStatusCode status, string body) =>
        new(
            new HttpClient(new StubHandler(status, body)),
            Options.Create(new MelhorEnvioSettings { Environment = MelhorEnvioSettings.Sandbox, ClientId = "id", ClientSecret = "secret", RedirectUri = "https://exemplo.test/cb" }),
            TimeProvider.System);

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
