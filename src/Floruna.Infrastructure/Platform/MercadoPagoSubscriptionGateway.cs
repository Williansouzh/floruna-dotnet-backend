using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Floruna.Application.Billing;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Floruna.Infrastructure.Platform;

/// <summary>
/// Assinatura do SaaS via Mercado Pago <c>preapproval</c>, cobrada na conta da PLATAFORMA (não confundir com o token de
/// cada loja, que recebe os pagamentos dos buquês). Anti-corruption layer: reais com casas decimais e snake_case ficam aqui.
/// </summary>
internal sealed class MercadoPagoSubscriptionGateway(HttpClient http, ILogger<MercadoPagoSubscriptionGateway> logger) : IPlatformSubscriptionGateway
{
    private static readonly Error CheckoutFailed = Error.Validation("VALIDATION_ERROR", "Erro ao iniciar a assinatura. Tente novamente.");
    private static readonly Error UpdateFailed = Error.Validation("VALIDATION_ERROR", "Não foi possível alterar sua assinatura agora.");
    private static readonly Error CancelFailed = Error.Validation("VALIDATION_ERROR", "Não foi possível cancelar agora. Tente novamente.");

    public async Task<Result<SubscriptionCheckout>> CreateAsync(string accessToken, SubscriptionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = Authorized(HttpMethod.Post, "preapproval", accessToken);
        message.Content = JsonContent.Create(new
        {
            reason = request.Reason,
            external_reference = request.ExternalReference,
            payer_email = request.PayerEmail,
            back_url = request.BackUrl,
            auto_recurring = new { frequency = 1, frequency_type = "months", transaction_amount = request.AmountCents / 100m, currency_id = "BRL" },
        });

        var (ok, body) = await SendAsync(message, cancellationToken);
        if (!ok || string.IsNullOrEmpty(body?.InitPoint) || string.IsNullOrEmpty(body.Id))
        {
            logger.LogError("Mercado Pago recusou a criação da assinatura.");
            return body?.Message is { Length: > 0 } text ? Error.Validation("VALIDATION_ERROR", text) : CheckoutFailed;
        }

        return new SubscriptionCheckout(body.Id, body.InitPoint);
    }

    public async Task<Result> UpdateAsync(string accessToken, string subscriptionId, string reason, long amountCents, CancellationToken cancellationToken)
    {
        using var message = Authorized(HttpMethod.Put, $"preapproval/{Uri.EscapeDataString(subscriptionId)}", accessToken);
        message.Content = JsonContent.Create(new { reason, auto_recurring = new { transaction_amount = amountCents / 100m, currency_id = "BRL" } });
        var (ok, body) = await SendAsync(message, cancellationToken);
        return ok ? Result.Success() : body?.Message is { Length: > 0 } text ? Error.Validation("VALIDATION_ERROR", text) : UpdateFailed;
    }

    public async Task<Result> CancelAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken)
    {
        using var message = Authorized(HttpMethod.Put, $"preapproval/{Uri.EscapeDataString(subscriptionId)}", accessToken);
        message.Content = JsonContent.Create(new { status = "cancelled" });
        using var response = await http.SendAsync(message, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Result.Success();
        }

        // Já cancelada no gateway: o estado local é a única coisa a corrigir.
        var body = await ReadAsync(response, cancellationToken);
        if (body?.Status == "cancelled")
        {
            return Result.Success();
        }

        logger.LogError("Mercado Pago recusou o cancelamento da assinatura ({Status}).", (int)response.StatusCode);
        return body?.Message is { Length: > 0 } text ? Error.Validation("VALIDATION_ERROR", text) : CancelFailed;
    }

    public async Task<Result<SubscriptionInfo>> GetAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken)
    {
        using var message = Authorized(HttpMethod.Get, $"preapproval/{Uri.EscapeDataString(subscriptionId)}", accessToken);
        var (ok, body) = await SendAsync(message, cancellationToken);
        return ok && body?.Id is { } id ? new SubscriptionInfo(id, body.Status ?? string.Empty, body.ExternalReference) : Error.Upstream("GATEWAY_UNAVAILABLE", "O gateway não respondeu.");
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string accessToken)
    {
        var message = new HttpRequestMessage(method, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return message;
    }

    private async Task<(bool Ok, MpPreapproval? Body)> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(message, cancellationToken);
            return (response.IsSuccessStatusCode, await ReadAsync(response, cancellationToken));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Mercado Pago (assinaturas) fora do ar.");
            return (false, null);
        }
    }

    private static async Task<MpPreapproval?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<MpPreapproval>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record MpPreapproval(
        string? Id, string? Status, string? Message,
        [property: JsonPropertyName("external_reference")] string? ExternalReference,
        [property: JsonPropertyName("init_point")] string? InitPoint);
}
