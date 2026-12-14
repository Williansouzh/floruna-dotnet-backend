using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Application.Shipping;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Shipping;

/// <summary>Cliente HTTP do Melhor Envio (OAuth2 + cálculo de frete). Sandbox e produção diferem só no endereço base.</summary>
internal sealed class MelhorEnvioClient(HttpClient http, IOptions<MelhorEnvioSettings> options, TimeProvider clock) : IMelhorEnvioClient
{
    /// <summary>Tudo que as Fases 1 e 2 usam, pedido de uma vez para a loja não precisar reautorizar na Fase 2.</summary>
    private const string Scopes = "shipping-calculate shipping-checkout shipping-generate shipping-print shipping-tracking shipping-companies cart-read cart-write users-read";

    private MelhorEnvioSettings Settings => options.Value;

    private string BaseUrl => Settings.Environment == MelhorEnvioSettings.Production ? "https://melhorenvio.com.br" : "https://sandbox.melhorenvio.com.br";

    public string AuthorizeUrl(string state) =>
        $"{BaseUrl}/oauth/authorize?client_id={Uri.EscapeDataString(Settings.ClientId)}&redirect_uri={Uri.EscapeDataString(Settings.RedirectUri)}"
        + $"&response_type=code&state={Uri.EscapeDataString(state)}&scope={Uri.EscapeDataString(Scopes)}";

    public Task<Result<MelhorEnvioTokens>> ExchangeCodeAsync(string code, CancellationToken cancellationToken) =>
        TokenAsync(
            [
                new("grant_type", "authorization_code"),
                new("client_id", Settings.ClientId),
                new("client_secret", Settings.ClientSecret),
                new("redirect_uri", Settings.RedirectUri),
                new("code", code),
            ],
            cancellationToken);

    public Task<Result<MelhorEnvioTokens>> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
        TokenAsync(
            [
                new("grant_type", "refresh_token"),
                new("client_id", Settings.ClientId),
                new("client_secret", Settings.ClientSecret),
                new("refresh_token", refreshToken),
            ],
            cancellationToken);

    public async Task<Result<IReadOnlyList<MelhorEnvioRate>>> CalculateAsync(string accessToken, MelhorEnvioCalculation calculation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(calculation);
        var package = calculation.Package;
        var body = new
        {
            from = new { postal_code = calculation.FromZip },
            to = new { postal_code = calculation.ToZip },
            package = new
            {
                height = package.HeightCm,
                width = package.WidthCm,
                length = package.LengthCm,
                weight = package.WeightGrams / 1000m, // a API pede kg
            },
            options = new { insurance_value = calculation.InsuranceCents / 100m, receipt = false, own_hand = false },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/v2/me/shipment/calculate") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(Settings.UserAgent);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "O Melhor Envio recusou o token da loja.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", $"O Melhor Envio respondeu {(int)response.StatusCode}.");
            }

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (json.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", "Resposta inesperada do Melhor Envio.");
            }

            IReadOnlyList<MelhorEnvioRate> rates = [.. json.RootElement.EnumerateArray().Select(ParseRate)];
            return Result.Success(rates);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "O Melhor Envio não respondeu.");
        }
    }

    private static MelhorEnvioRate ParseRate(JsonElement item)
    {
        var id = item.TryGetProperty("id", out var idElement) ? idElement.ToString() : string.Empty;
        var name = Text(item, "name");
        var carrier = item.TryGetProperty("company", out var company) && company.ValueKind == JsonValueKind.Object ? Text(company, "name") : string.Empty;
        var error = item.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String ? errorElement.GetString() : null;

        // Preço da conta da loja (com desconto de contrato) quando existir; senão o de tabela.
        var price = Money(item, "custom_price") ?? Money(item, "price") ?? 0;
        var days = Integer(item, "custom_delivery_time") ?? Integer(item, "delivery_time") ?? 0;
        return new MelhorEnvioRate(id, name, carrier, price, days, error);
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    /// <summary>O preço chega como texto ("17.04") ou número, conforme a versão do serviço; vira centavos sem passar por ponto flutuante.</summary>
    private static long? Money(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        var raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var reais) ? (long)Math.Round(reais * 100m, MidpointRounding.AwayFromZero) : null;
    }

    private static int? Integer(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

    private async Task<Result<MelhorEnvioTokens>> TokenAsync(List<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/oauth/token") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(Settings.UserAgent);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            {
                // invalid_grant / invalid_client / code já usado: a autorização não serve mais.
                return Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "O Melhor Envio recusou a autorização.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", $"O Melhor Envio respondeu {(int)response.StatusCode}.");
            }

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = json.RootElement;
            var access = Text(root, "access_token");
            var refresh = Text(root, "refresh_token");
            if (access.Length == 0 || refresh.Length == 0)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", "Resposta de token inesperada do Melhor Envio.");
            }

            var now = clock.GetUtcNow();
            var seconds = Integer(root, "expires_in") ?? (int)TimeSpan.FromDays(30).TotalSeconds;
            // O refresh token vale 45 dias (documentação do Melhor Envio); a resposta não traz esse prazo.
            return new MelhorEnvioTokens(access, refresh, now.AddSeconds(seconds), now.AddDays(45));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "O Melhor Envio não respondeu.");
        }
    }
}
