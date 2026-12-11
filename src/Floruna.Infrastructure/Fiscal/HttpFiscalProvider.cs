using System.Net.Http.Json;
using System.Text.Json;
using Floruna.Application.Fiscal;
using Floruna.SharedKernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Fiscal;

public sealed class FiscalProviderOptions
{
    public const string SectionName = "Fiscal";

    /// <summary>Endpoint neutro do provedor; ele traduz para Focus, PlugNotas etc. Vazio = provedor não configurado.</summary>
    public string? ProviderUrl { get; set; }

    public string? ProviderToken { get; set; }
}

/// <summary>Adaptador HTTP neutro do provedor fiscal da plataforma (mesmo contrato do Nest: <c>POST /documents/{id}/cancel</c>).</summary>
internal sealed class HttpFiscalProvider(HttpClient http, IOptions<FiscalProviderOptions> options, IHostEnvironment environment) : IFiscalProvider
{
    public async Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ProviderUrl) || string.IsNullOrWhiteSpace(settings.ProviderToken))
        {
            return Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "Provedor fiscal não configurado na plataforma.");
        }

        if (environment.IsProduction() && !settings.ProviderUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "O provedor fiscal deve usar HTTPS em produção.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{settings.ProviderUrl.TrimEnd('/')}/documents/{Uri.EscapeDataString(providerId)}/cancel")
        {
            Content = JsonContent.Create(new { reason }),
        };
        request.Headers.Authorization = new("Bearer", settings.ProviderToken);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return Result.Success();
            }

            var message = await ReadMessageAsync(response, cancellationToken);
            return Error.Upstream("FISCAL_PROVIDER_ERROR", message ?? $"Cancelamento fiscal respondeu HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Upstream("FISCAL_PROVIDER_ERROR", "O provedor fiscal não respondeu.");
        }
    }

    private static async Task<string?> ReadMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return body.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
