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
    private const string Scopes = "shipping-calculate shipping-cancel shipping-checkout shipping-generate shipping-print shipping-tracking shipping-companies cart-read cart-write users-read";

    /// <summary>A cotação roda dentro do checkout: passou disso, vale a contingência da loja.</summary>
    private static readonly TimeSpan QuoteTimeout = TimeSpan.FromSeconds(8);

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

        using var quoteWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quoteWindow.CancelAfter(QuoteTimeout);
        try
        {
            using var response = await http.SendAsync(request, quoteWindow.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "O Melhor Envio recusou o token da loja.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", $"O Melhor Envio respondeu {(int)response.StatusCode}.");
            }

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(quoteWindow.Token), cancellationToken: quoteWindow.Token);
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

    public async Task<Result<MelhorEnvioCartItem>> AddToCartAsync(string accessToken, MelhorEnvioShipment shipment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shipment);
        if (!int.TryParse(shipment.ServiceId, NumberStyles.None, CultureInfo.InvariantCulture, out var service))
        {
            return Error.Conflict("MELHOR_ENVIO_REJECTED", "O serviço de frete do pedido não é válido para o Melhor Envio.");
        }

        var package = shipment.Package;
        var options = new Dictionary<string, object?>
        {
            ["insurance_value"] = shipment.InsuranceCents / 100m,
            ["receipt"] = false,
            ["own_hand"] = false,
            ["reverse"] = false,
            ["non_commercial"] = shipment.NonCommercial,
            ["platform"] = "Floruna",
            ["tags"] = new[] { new { tag = shipment.Reference, url = (string?)null } },
        };
        if (!shipment.NonCommercial && shipment.InvoiceKey is not null)
        {
            options["invoice"] = new { key = shipment.InvoiceKey };
        }

        var body = new
        {
            service,
            from = PartyBody(shipment.From),
            to = PartyBody(shipment.To),
            products = shipment.Products.Select(p => new { name = p.Name, quantity = p.Quantity.ToString(CultureInfo.InvariantCulture), unitary_value = (p.UnitPriceCents / 100m).ToString("0.00", CultureInfo.InvariantCulture) }),
            volumes = new[] { new { height = package.HeightCm, width = package.WidthCm, length = package.LengthCm, weight = package.WeightGrams / 1000m } },
            options,
        };

        return await PostAsync<MelhorEnvioCartItem>(
            "/api/v2/me/cart", accessToken, body,
            root =>
            {
                var id = Text(root, "id");
                return id.Length == 0
                    ? Error.Upstream("MELHOR_ENVIO_ERROR", "O Melhor Envio não devolveu o identificador do envio.")
                    : new MelhorEnvioCartItem(id, Text(root, "protocol"), Money(root, "price") ?? 0);
            },
            cancellationToken);
    }

    public async Task<Result> CheckoutAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        var result = await PostAsync<bool>(
            "/api/v2/me/shipment/checkout", accessToken, new { orders = new[] { cartItemId } },
            root =>
            {
                // Quando a resposta traz a compra, ela precisa estar paga; sem o campo, o 2xx basta.
                var status = root.TryGetProperty("purchase", out var purchase) && purchase.ValueKind == JsonValueKind.Object ? Text(purchase, "status") : string.Empty;
                return status.Length > 0 && !string.Equals(status, "paid", StringComparison.OrdinalIgnoreCase)
                    ? Error.Conflict("MELHOR_ENVIO_REJECTED", "O Melhor Envio não confirmou o pagamento da etiqueta.")
                    : Result<bool>.Success(true);
            },
            cancellationToken);
        if (result.IsSuccess)
        {
            return Result.Success();
        }

        // A resposta do pagamento pode se perder (timeout) depois de o Melhor Envio já ter cobrado: a repetição volta 422
        // "já foram pagas". Confere o estado real antes de tratar como falha, para a retomada seguir para a geração.
        if (result.Error.Code == "MELHOR_ENVIO_REJECTED" && result.Error.Message.Contains("pagas", StringComparison.OrdinalIgnoreCase))
        {
            var tracking = await TrackAsync(accessToken, cartItemId, cancellationToken);
            if (tracking.IsSuccess && tracking.Value.Status is not ("" or "pending" or "canceled" or "cancelled" or "expired"))
            {
                return Result.Success();
            }
        }

        return Result.Failure(result.Error);
    }

    public async Task<Result> GenerateAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        var result = await PostAsync<bool>(
            "/api/v2/me/shipment/generate", accessToken, new { orders = new[] { cartItemId } },
            root =>
            {
                // Resposta por envio: { "<id>": { "status": true, "message": "..." } }.
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(cartItemId, out var entry) && entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("status", out var ok) && ok.ValueKind == JsonValueKind.False)
                {
                    var message = Text(entry, "message");
                    return Error.Conflict("MELHOR_ENVIO_REJECTED", message.Length > 0 ? message : "O Melhor Envio não conseguiu gerar a etiqueta.");
                }

                return Result<bool>.Success(true);
            },
            cancellationToken);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    public Task<Result<string>> PrintAsync(string accessToken, string cartItemId, CancellationToken cancellationToken) =>
        PostAsync<string>(
            "/api/v2/me/shipment/print", accessToken, new { mode = "public", orders = new[] { cartItemId } },
            root => Text(root, "url") is { Length: > 0 } url ? url : Error.Upstream("MELHOR_ENVIO_ERROR", "O Melhor Envio não devolveu o link da etiqueta."),
            cancellationToken);

    public Task<Result<MelhorEnvioTracking>> TrackAsync(string accessToken, string cartItemId, CancellationToken cancellationToken) =>
        PostAsync<MelhorEnvioTracking>(
            "/api/v2/me/shipment/tracking", accessToken, new { orders = new[] { cartItemId } },
            root =>
            {
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(cartItemId, out var entry) || entry.ValueKind != JsonValueKind.Object)
                {
                    return Error.Upstream("MELHOR_ENVIO_ERROR", "O Melhor Envio não devolveu o rastreio do envio.");
                }

                var code = Text(entry, "tracking");
                return new MelhorEnvioTracking(Text(entry, "status"), code.Length > 0 ? code : Text(entry, "melhorenvio_tracking"));
            },
            cancellationToken);

    public async Task<Result> CancelAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        var result = await PostAsync<bool>(
            "/api/v2/me/shipment/cancel", accessToken, new { order = new { id = cartItemId, reason_id = "2", description = "Cancelado pela loja no painel da Floruna" } },
            root =>
            {
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(cartItemId, out var entry) && entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("canceled", out var done) && done.ValueKind == JsonValueKind.False)
                {
                    return Error.Conflict("MELHOR_ENVIO_REJECTED", "O Melhor Envio não aceitou o cancelamento (a transportadora já pode ter coletado o envio).");
                }

                return Result<bool>.Success(true);
            },
            cancellationToken);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    private static Dictionary<string, object?> PartyBody(MelhorEnvioParty party)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = party.Name,
            ["phone"] = party.Phone,
            ["email"] = party.Email,
            ["address"] = party.Street,
            ["complement"] = party.Complement,
            ["number"] = party.Number,
            ["district"] = party.District,
            ["city"] = party.City,
            ["country_id"] = "BR",
            ["postal_code"] = party.PostalCode,
            ["state_abbr"] = party.StateAbbr,
        };

        // Pessoa física manda só "document"; empresa, "company_document".
        body[party.IsCompany ? "company_document" : "document"] = party.Document;
        return body;
    }

    /// <summary>POST autenticado em JSON. 401/403 = token recusado; 400/422 = dados recusados (mensagem do serviço); resto = falha do serviço.</summary>
    private async Task<Result<T>> PostAsync<T>(string path, string accessToken, object body, Func<JsonElement, Result<T>> parse, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{path}") { Content = JsonContent.Create(body) };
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

            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                var message = ErrorMessage(raw);
                // "Unauthenticated." também chega como 400 em alguns pontos da API.
                return message.StartsWith("Unauthenticated", StringComparison.OrdinalIgnoreCase)
                    ? Error.Unauthorized("MELHOR_ENVIO_UNAUTHENTICATED", "O Melhor Envio recusou o token da loja.")
                    : Error.Conflict("MELHOR_ENVIO_REJECTED", message.Length > 0 ? message : "O Melhor Envio recusou os dados do envio.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return Error.Upstream("MELHOR_ENVIO_ERROR", $"O Melhor Envio respondeu {(int)response.StatusCode}.");
            }

            // 2xx sem corpo (o pagamento responde 204 em produção) é sucesso sem conteúdo, não resposta quebrada: cada
            // parse decide o que fazer com um objeto vazio (o pagamento, por exemplo, aceita o 2xx).
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            return parse(json.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Unavailable("MELHOR_ENVIO_UNAVAILABLE", "O Melhor Envio não respondeu.");
        }
    }

    /// <summary>Primeira mensagem legível do corpo de erro ("message", "error" ou o primeiro item de "errors"); o formato varia entre os endpoints.</summary>
    private static string ErrorMessage(string raw)
    {
        try
        {
            using var json = JsonDocument.Parse(raw);
            return FirstText(json.RootElement, "errors") ?? FirstText(json.RootElement, "error") ?? FirstText(json.RootElement, "message") ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string? FirstText(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return Dig(value);

        static string? Dig(JsonElement node)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.String:
                    return node.GetString();
                case JsonValueKind.Array:
                    return node.EnumerateArray().Select(Dig).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                case JsonValueKind.Object:
                    return node.EnumerateObject().Select(p => Dig(p.Value)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                default:
                    return null;
            }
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
