using System.Net;
using System.Net.Sockets;
using System.Text;
using Floruna.Application.Integrations;

namespace Floruna.Infrastructure.Integrations;

/// <summary>
/// HTTP de saída dos webhooks. Sem redirecionamento (um 302 levaria a requisição a outro endereço sem passar pela política) e
/// com a conexão feita só para IP público: fecha o SSRF por DNS que aponta para a rede privada.
/// </summary>
internal sealed class HttpWebhookTransport(HttpClient http) : IWebhookTransport
{
    private const int MaxBodyBytes = 4_096;

    public async Task<WebhookTransportResponse> PostAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(headers);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var text = string.Empty;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxBodyBytes];
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
            text = Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (HttpRequestException)
        {
            // o status vale mesmo sem corpo legível
        }

        return new WebhookTransportResponse((int)response.StatusCode, text);
    }

    /// <summary>Conecta só a endereço público; resolve o nome aqui para validar o IP que de fato será usado.</summary>
    internal static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await System.Net.Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        var allowed = addresses.Where(IsPublic).ToArray();
        if (allowed.Length == 0 || allowed.Length != addresses.Length)
        {
            throw new HttpRequestException("Endereço privado não é permitido.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !(bytes[0] == 10 || bytes[0] == 0 || bytes[0] >= 224
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)),
            AddressFamily.InterNetworkV6 => (bytes[0] & 0xFE) != 0xFC,
            _ => false,
        };
    }
}
