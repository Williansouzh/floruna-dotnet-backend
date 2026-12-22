using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Floruna.Application.Fiscal;
using Floruna.Domain.Fiscal;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Fiscal;

/// <summary>
/// Emissoras já sincronizadas por este processo: CNPJ → impressão digital do cadastro enviado. Só evita reenviar o certificado a cada
/// nota; perder o conteúdo (reinício, outra réplica) apenas repete um cadastro que é idempotente e gratuito no provedor.
/// </summary>
internal sealed class DotCompanyEmitterCache
{
    private readonly ConcurrentDictionary<string, string> _synced = new();

    public bool IsCurrent(string cnpj, string fingerprint) => _synced.TryGetValue(cnpj, out var known) && known == fingerprint;

    public void Remember(string cnpj, string fingerprint) => _synced[cnpj] = fingerprint;
}

/// <summary>
/// Provedor DotCompany (docs/plano-fiscal.md). Emite NFC-e da venda no balcão: a API deles só aceita consumidor presente, então pedido
/// online (e nota com CNPJ do comprador) é NF-e e ainda não está aqui; a recusa explica isso na tela.
/// </summary>
/// <remarks>
/// <para><b>Uma venda, uma nota:</b> o pedido vai em <c>referencia</c>, e o provedor devolve o documento já criado em vez de emitir outro;
/// só recusa e cancelamento a liberam. A chave de idempotência cobre a repetição da mesma chamada.</para>
/// <para><b>Nota pendente:</b> repetir a emissão só devolveria a resposta antiga. Com <see cref="FiscalEmitRequest.PendingProviderId"/> a
/// chamada é a retransmissão, que pergunta à SEFAZ antes de reenviar.</para>
/// </remarks>
internal sealed class DotCompanyFiscalProvider(HttpClient http, IOptions<FiscalProviderOptions> options, DotCompanyEmitterCache emitters) : IFiscalProvider
{
    public const string Name = "dotcompany";
    public const string DefaultUrl = "https://api.dotcompany.com.br";

    private const string ErrorCode = "FISCAL_PROVIDER_ERROR";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly Dictionary<string, string> PaymentMethods = new(StringComparer.Ordinal)
    {
        ["dinheiro"] = "dinheiro",
        ["pix"] = "pix_estatico", // no balcão o Pix é conferido à mão, sem integração com o banco
        ["cartao_debito"] = "debito",
        ["cartao_credito"] = "credito",
        ["outro"] = "outro",
    };

    /// <summary>A NF-e deles sai sempre com <c>indPres</c> 1 (presencial) e recusa outro valor: seria declarar errado à SEFAZ.</summary>
    public bool EmitsOnlineOrders => false;

    public async Task<Result<FiscalEmitResult>> EmitAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        if (request.DocType != FiscalDocTypes.Nfce)
        {
            return Rejected("Nota com CNPJ do comprador (NF-e) ainda não está disponível. Emita sem CNPJ ou fale com o contador.");
        }

        if (request.Order.Origin != "pdv")
        {
            return Rejected("Pedido online precisa de NF-e, que ainda não está disponível. A NFC-e vale só para a venda no balcão.");
        }

        var synced = await SyncEmitterAsync(request, cancellationToken);
        if (synced is not null)
        {
            return synced;
        }

        if (request.PendingProviderId.Length > 0)
        {
            return await RetransmitAsync(request, cancellationToken);
        }

        var reply = await SendAsync(HttpMethod.Post, "nfce", JsonContent.Create(Coupon(request), options: Json), request.IdempotencyKey, cancellationToken);
        return reply.Code == "IDEMPOTENCY_KEY_ORPHANED" ? await FindAsync(request, cancellationToken) : Read(reply);
    }

    public async Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        if (!long.TryParse(providerId, NumberStyles.None, CultureInfo.InvariantCulture, out var noteId))
        {
            return Error.Upstream(ErrorCode, "Esta nota não foi emitida pelo provedor atual.");
        }

        // Chave nova a cada pedido: cancelar nota já cancelada é inofensivo (ja_cancelada), e um 4xx ficaria preso à chave antiga.
        var body = JsonContent.Create(new { nota_id = noteId, justificativa = reason.Length > 255 ? reason[..255] : reason });
        var reply = await SendAsync(HttpMethod.Post, "nfe/cancelar", body, $"cancel:{noteId}:{Guid.NewGuid():N}", cancellationToken);
        return reply.IsSuccess && (Flag(reply.Body, "success") || Flag(reply.Body, "ja_cancelada"))
            ? Result.Success()
            : Error.Upstream(ErrorCode, reply.Message ?? "O provedor fiscal não confirmou o cancelamento.");
    }

    public async Task<Result<string>> GetXmlAsync(string providerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        var reply = await SendAsync(HttpMethod.Get, $"nfe/xml?nota_id={Uri.EscapeDataString(providerId)}", null, null, cancellationToken);
        return reply.IsSuccess && Text(reply.Body, "xml") is { Length: > 0 } xml
            ? xml
            : Error.Upstream(ErrorCode, reply.Message ?? "O provedor fiscal não devolveu o XML da nota.");
    }

    /// <summary>Cadastra certificado, ambiente, endereço e CSC quando algo mudou. Null = pronto para emitir.</summary>
    private async Task<Result<FiscalEmitResult>?> SyncEmitterAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        var issuer = request.Issuer;
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { issuer, request.Environment }))));
        if (emitters.IsCurrent(issuer.Cnpj, fingerprint))
        {
            return null;
        }

        byte[] certificate;
        try
        {
            // O painel pode mandar o arquivo como data URL ("data:...;base64,XXXX").
            certificate = Convert.FromBase64String(issuer.CertificateA1[(issuer.CertificateA1.IndexOf(',', StringComparison.Ordinal) + 1)..]);
        }
        catch (FormatException)
        {
            return Rejected("Certificado A1 ilegível: envie o arquivo .pfx de novo no perfil fiscal.");
        }

        if (!TryReadCnpj(certificate, issuer.CertificatePassword, out var certificateCnpj))
        {
            return Rejected("Não foi possível abrir o certificado A1: confira o arquivo e a senha no perfil fiscal.");
        }

        // Conferido ANTES de enviar: o provedor cadastra pelo CNPJ do certificado, e uma loja não pode mexer na emissora de outra.
        if (certificateCnpj != issuer.Cnpj)
        {
            return Rejected("O certificado A1 é de outro CNPJ, diferente do informado no perfil fiscal.");
        }

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(certificate), "certificado", "certificado.pfx" },
            { new StringContent(issuer.CertificatePassword), "senha" },
            { new StringContent(request.Environment == FiscalEnvironments.Producao ? "1" : "2"), "tp_amb" },
        };
        var registered = await SendAsync(HttpMethod.Post, "emitters", form, null, cancellationToken);
        if (!registered.IsSuccess)
        {
            return Failure(registered);
        }

        var profile = JsonContent.Create(
            new
            {
                inscricao_estadual = issuer.InscricaoEstadual,
                logradouro = issuer.Address.Street,
                numero = issuer.Address.Number,
                complemento = NullIfEmpty(issuer.Address.Complement),
                bairro = issuer.Address.Neighborhood,
                cidade = issuer.Address.City,
                uf = issuer.Address.State,
                cep = issuer.Address.ZipCode,
                crt = issuer.Regime switch { "simples" => "1", "mei" => "4", _ => "3" },
                serie_nfe = "1",
                serie_nfce = "1",
                nfec_csc = issuer.Csc,
                nfec_idcsc = issuer.CscId,
            },
            options: Json);
        var saved = await SendAsync(HttpMethod.Put, $"emitters/{issuer.Cnpj}/fiscal-profile?ref_type=cnpj", profile, null, cancellationToken);
        if (!saved.IsSuccess)
        {
            return Failure(saved);
        }

        emitters.Remember(issuer.Cnpj, fingerprint);
        return null;
    }

    private async Task<Result<FiscalEmitResult>> RetransmitAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        if (!long.TryParse(request.PendingProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var noteId))
        {
            return Error.Upstream(ErrorCode, "A nota pendente não é do provedor atual.");
        }

        var body = JsonContent.Create(new { nota_id = noteId, emitter_cnpj = request.Issuer.Cnpj });
        return Read(await SendAsync(HttpMethod.Post, "nfce/contingencia/retransmitir", body, $"retransmitir:{noteId}:{Guid.NewGuid():N}", cancellationToken));
    }

    /// <summary>A primeira tentativa morreu no provedor depois de começar: procura a nota pelo pedido, em vez de arriscar uma segunda.</summary>
    private async Task<Result<FiscalEmitResult>> FindAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(
            HttpMethod.Get, $"nfe?modelo=65&limit=1&emitter_cnpj={request.Issuer.Cnpj}&referencia={Uri.EscapeDataString(request.Order.Id)}", null, null, cancellationToken);
        if (reply.IsSuccess && reply.Body.TryGetProperty("documentos", out var found) && found.ValueKind == JsonValueKind.Array && found.GetArrayLength() == 1
            && Text(found[0], "documento_id") is { Length: > 0 } id)
        {
            return new FiscalEmitResult(id, "processing", "", "", "", "", "", "", "");
        }

        return Error.Upstream(ErrorCode, "O provedor não confirmou se a nota saiu. Confira no painel dele antes de emitir de novo.");
    }

    private static object Coupon(FiscalEmitRequest request)
    {
        var usesCsosn = request.Issuer.Regime is "simples" or "mei";
        return new
        {
            emitter_cnpj = request.Issuer.Cnpj,
            referencia = request.Order.Id,
            presenca = "1",
            itens = request.Order.Items.Select(i => new
            {
                codigo_produto = i.Code,
                descricao = i.Description,
                ncm = i.Ncm,
                cest = NullIfEmpty(i.Cest),
                cfop = i.Cfop,
                origem = i.Origem,
                unidade = i.Unidade.ToUpperInvariant(),
                quantidade = i.Quantity,
                valor_unitario = Reais(i.UnitPrice),
                csosn = usesCsosn ? NullIfEmpty(i.Csosn) : null,
                cst_icms = usesCsosn ? null : NullIfEmpty(i.Cst),
            }),
            desconto_total = request.Order.Discount > 0 ? Reais(request.Order.Discount) : (decimal?)null,
            pagamentos = request.Order.Payments.Where(p => p.Amount > 0).Select(p => new
            {
                forma = PaymentMethods.GetValueOrDefault(p.Method, "outro"),
                valor = Reais(p.Amount),
                descricao = PaymentMethods.GetValueOrDefault(p.Method, "outro") == "outro" ? "Outra forma" : null,
            }),
        };
    }

    private static Result<FiscalEmitResult> Read(Reply reply)
    {
        if (!reply.IsSuccess)
        {
            return Failure(reply);
        }

        var body = reply.Body;
        var id = Text(body, "nota_id");
        if (Flag(body, "autorizada"))
        {
            var key = Text(body, "chave_acesso");
            var links = body.TryGetProperty("links", out var l) ? l : default;
            return new FiscalEmitResult(
                id, "authorized", key,
                Text(body, "numero") is { Length: > 0 } number ? number : FromKey(key, 25, 9),
                Text(body, "serie") is { Length: > 0 } series ? series : FromKey(key, 22, 3),
                Text(body, "protocolo"),
                // danfe_url exige a chave da API: o que serve para abrir no navegador é o link público ou a consulta do QR Code.
                FirstUrl(Text(links, "pdf"), Text(links, "visualizar"), Text(body, "qr_code")),
                FirstUrl(Text(links, "xml")),
                string.Empty);
        }

        if (Flag(body, "pendente"))
        {
            return id.Length > 0
                ? new FiscalEmitResult(id, "processing", "", "", "", "", "", "", "")
                : Error.Upstream(ErrorCode, "O provedor recebeu a nota, mas não devolveu o número dela.");
        }

        return Rejected(reply.Message ?? "Documento rejeitado pela SEFAZ.");
    }

    /// <summary>400 e 422 dizem que os dados estão errados (repetir não resolve); o resto é passageiro ou da plataforma, e a fila repete.</summary>
    private static Result<FiscalEmitResult> Failure(Reply reply) => reply.Status switch
    {
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => Rejected(reply.Message ?? "O provedor fiscal recusou os dados da nota."),
        HttpStatusCode.PaymentRequired => Error.Upstream(ErrorCode, "A emissão está pausada por falta de saldo no provedor fiscal. Avise o suporte da plataforma."),
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Error.Upstream(ErrorCode, "O provedor fiscal recusou a credencial da plataforma. Avise o suporte."),
        _ => Error.Upstream(ErrorCode, reply.Message ?? "O provedor fiscal não respondeu."),
    };

    private async Task<Reply> SendAsync(HttpMethod method, string path, HttpContent? content, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var root = string.IsNullOrWhiteSpace(options.Value.ProviderUrl) ? DefaultUrl : options.Value.ProviderUrl.TrimEnd('/');
        using var request = new HttpRequestMessage(method, $"{root}/api/v1/{path}") { Content = content };
        request.Headers.Authorization = new("Bearer", options.Value.ProviderToken);
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            JsonElement body = default;
            try
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // sem corpo JSON: só o status HTTP vale
            }

            var code = response.Headers.TryGetValues("X-Error-Code", out var values) ? values.First() : Text(body, "error_code");
            // 2xx sem objeto JSON não diz se a nota saiu: conta como falha, nunca como recusa.
            return new Reply(response.IsSuccessStatusCode && body.ValueKind == JsonValueKind.Object, response.StatusCode, body, code, MessageOf(body));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new Reply(false, null, default, string.Empty, null);
        }
    }

    /// <summary>O provedor responde o motivo em formatos diferentes conforme a camada que recusou.</summary>
    private static string? MessageOf(JsonElement body)
    {
        foreach (var name in (string[])["erro", "error", "detail", "message"])
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var value))
            {
                continue;
            }

            var text = value.ValueKind == JsonValueKind.Object
                ? Text(value, "mensagem") is { Length: > 0 } message ? message : Text(value, "message")
                : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>CNPJ do titular no certificado ICP-Brasil: fica no nome comum, "RAZAO SOCIAL:CNPJ".</summary>
    private static bool TryReadCnpj(byte[] pfx, string password, out string cnpj)
    {
        cnpj = string.Empty;
        try
        {
            using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
                pfx, password, System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet);
            var name = certificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
            cnpj = name[(name.LastIndexOf(':') + 1)..].Trim();
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static Error NotConfigured() => Error.Unavailable("FISCAL_PROVIDER_UNAVAILABLE", "Provedor fiscal não configurado na plataforma.");

    private static FiscalEmitResult Rejected(string message) => new(string.Empty, "rejected", "", "", "", "", "", "", message);

    private static decimal Reais(long cents) => cents / 100m;

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string FromKey(string key, int start, int length) => key.Length == 44 ? key.Substring(start, length).TrimStart('0') : string.Empty;

    private static string FirstUrl(params string[] candidates) =>
        candidates.FirstOrDefault(c => c.Length is > 0 and <= 500 && c.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

    private static bool Flag(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.String => value.GetString() ?? string.Empty, JsonValueKind.Number => value.GetRawText(), _ => string.Empty }
            : string.Empty;

    /// <summary><c>Status</c> nulo = a resposta não chegou.</summary>
    private sealed record Reply(bool IsSuccess, HttpStatusCode? Status, JsonElement Body, string Code, string? Message);
}
