using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Floruna.Application.Integrations;

namespace Floruna.Infrastructure.Integrations;

/// <summary>
/// POST do webhook. Sem redirecionamento (um 30x apontando para a rede interna anularia a checagem da URL) e com timeout
/// curto. Erro de rede vira resultado sem status, nunca exceção: quem decide a nova tentativa é o handler.
/// </summary>
internal sealed partial class HttpWebhookSender(HttpClient http) : IWebhookSender
{
    public const string ClientName = "webhooks";
    private const int Snippet = 200;

    public async Task<WebhookSendResult> SendAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(headers);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("FloraLis-Webhooks", "1.0"));
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return new WebhookSendResult((int)response.StatusCode, Clean(text));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new WebhookSendResult(null, ex is TaskCanceledException ? "Tempo esgotado." : Clean(ex.Message));
        }
    }

    /// <summary>Uma linha, curta e sem segredo (o log de entrega não guarda token).</summary>
    private static string Clean(string text)
    {
        var line = Spaces().Replace(text, " ").Trim();
        line = Bearer().Replace(line, "Bearer [redacted]");
        line = Secret().Replace(line, "[secret]");
        return line.Length > Snippet ? line[..Snippet] : line;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"whsec_[A-Za-z0-9_-]+")]
    private static partial Regex Secret();
}
