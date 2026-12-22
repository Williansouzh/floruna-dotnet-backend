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

    /// <summary><c>notasdev</c> ou vazio (endpoint neutro em <see cref="ProviderUrl"/>).</summary>
    public string? Provider { get; set; }

    /// <summary>Endpoint neutro do provedor; ele traduz para Focus, PlugNotas etc. Vazio = provedor não configurado.</summary>
    public string? ProviderUrl { get; set; }

    public string? ProviderToken { get; set; }

    /// <summary>
    /// Liga a NF-e dos pedidos online (e o CPF/CNPJ no checkout) nas lojas com perfil fiscal ativo. Desligado até o contador confirmar as
    /// regras listadas em docs/plano-fiscal.md, etapa 3.
    /// </summary>
    public bool OnlineOrders { get; set; }
}

/// <summary>Adaptador HTTP neutro do provedor fiscal da plataforma (mesmo contrato do Nest: <c>POST /documents/{id}/cancel</c>).</summary>
internal sealed class HttpFiscalProvider(HttpClient http, IOptions<FiscalProviderOptions> options, IHostEnvironment environment) : IFiscalProvider
{
    public bool EmitsOnlineOrders => true;

    public async Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        var settings = Configured();
        if (settings.IsFailure)
        {
            return settings.Error;
        }

        using var request = Build($"{settings.Value.ProviderUrl!.TrimEnd('/')}/documents/{Uri.EscapeDataString(providerId)}/cancel", new { reason }, settings.Value);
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

    public async Task<Result<string>> GetXmlAsync(string providerId, CancellationToken cancellationToken)
    {
        var file = await DownloadAsync(providerId, "xml", cancellationToken);
        return file.IsFailure ? file.Error : System.Text.Encoding.UTF8.GetString(file.Value);
    }

    public async Task<Result<string>> GetCancellationXmlAsync(string providerId, CancellationToken cancellationToken)
    {
        var file = await DownloadAsync(providerId, "cancellation-xml", cancellationToken);
        return file.IsFailure ? file.Error : System.Text.Encoding.UTF8.GetString(file.Value);
    }

    public Task<Result<byte[]>> GetDanfeAsync(string providerId, CancellationToken cancellationToken) => DownloadAsync(providerId, "pdf", cancellationToken);

    private async Task<Result<byte[]>> DownloadAsync(string providerId, string kind, CancellationToken cancellationToken)
    {
        var settings = Configured();
        if (settings.IsFailure)
        {
            return settings.Error;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{settings.Value.ProviderUrl!.TrimEnd('/')}/documents/{Uri.EscapeDataString(providerId)}/{kind}");
        request.Headers.Authorization = new("Bearer", settings.Value.ProviderToken);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsByteArrayAsync(cancellationToken)
                : Error.Upstream("FISCAL_PROVIDER_ERROR", $"O arquivo da nota respondeu HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Upstream("FISCAL_PROVIDER_ERROR", "O provedor fiscal não respondeu.");
        }
    }

    public async Task<Result<FiscalEmitResult>> EmitAsync(FiscalEmitRequest emit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(emit);
        var settings = Configured();
        if (settings.IsFailure)
        {
            return settings.Error;
        }

        using var request = Build($"{settings.Value.ProviderUrl!.TrimEnd('/')}/documents", emit, settings.Value);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            JsonElement? body = null;
            try
            {
                body = (await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken)).RootElement.Clone();
            }
            catch (JsonException)
            {
                // sem corpo JSON: só o status HTTP vale
            }

            string Text(string name) => body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
            if (!response.IsSuccessStatusCode || body is not { ValueKind: JsonValueKind.Object })
            {
                var message = Text("message");
                return Error.Upstream("FISCAL_PROVIDER_ERROR", message.Length > 0 ? message : $"Provedor fiscal respondeu HTTP {(int)response.StatusCode}.");
            }

            return new FiscalEmitResult(
                Text("id"), Text("status"), Text("chave"), Text("numero"), Text("serie"), Text("protocolo"), Text("danfeUrl"), Text("xmlUrl"), Text("message"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Upstream("FISCAL_PROVIDER_ERROR", "O provedor fiscal não respondeu.");
        }
    }

    private Result<FiscalProviderOptions> Configured()
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ProviderUrl) || string.IsNullOrWhiteSpace(settings.ProviderToken))
        {
            return Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "Provedor fiscal não configurado na plataforma.");
        }

        return environment.IsProduction() && !settings.ProviderUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "O provedor fiscal deve usar HTTPS em produção.")
            : settings;
    }

    private static HttpRequestMessage Build(string url, object body, FiscalProviderOptions settings)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", settings.ProviderToken);
        return request;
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
