using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
internal sealed class FiscalEmitterCache
{
    private readonly ConcurrentDictionary<string, string> _synced = new();

    public bool IsCurrent(string cnpj, string fingerprint) => _synced.TryGetValue(cnpj, out var known) && known == fingerprint;

    public void Remember(string cnpj, string fingerprint) => _synced[cnpj] = fingerprint;

    public void Forget(string cnpj) => _synced.TryRemove(cnpj, out _);
}

/// <summary>
/// Provedor notas.dev (docs/plano-fiscal.md). Emite NFC-e da venda no balcão e, com <see cref="FiscalProviderOptions.OnlineOrders"/>, NF-e
/// da entrega pedida pela internet. O que ainda não tem regra confirmada é recusado com o motivo na tela.
/// </summary>
/// <remarks>
/// <para><b>Ambiente:</b> sem o campo <c>ambiente</c> a nota vai para PRODUÇÃO; por isso ele vai em toda emissão.</para>
/// <para><b>Uma venda, uma nota:</b> a chave de idempotência fica ligada ao documento para sempre; repetir a mesma chave devolve a
/// mesma nota. Só uma recusa muda a chave (ver <see cref="FiscalDocument.EmissionKey"/>).</para>
/// <para><b>Id guardado:</b> <c>nfce:{cnpj}:{id}</c>. Toda rota deles precisa do tipo e da empresa, e assim cancelar ou baixar o XML
/// não depende do perfil atual da loja.</para>
/// </remarks>
internal sealed class NotasDevFiscalProvider(HttpClient http, IOptions<FiscalProviderOptions> options, FiscalEmitterCache emitters) : IFiscalProvider
{
    public const string Name = "notasdev";
    public const string DefaultUrl = "https://notas.dev";

    private const string ErrorCode = "FISCAL_PROVIDER_ERROR";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Recusas que só uma pessoa resolve: repetir sozinho daria o mesmo erro.</summary>
    private static readonly HashSet<string> NeedsPerson = new(StringComparer.Ordinal) { "csc_ausente", "cnpj_divergente", "cnpj_em_outra_conta" };

    public bool EmitsOnlineOrders => options.Value.OnlineOrders;

    public async Task<Result<FiscalEmitResult>> EmitAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        // Antes de tudo: nota pendente já saiu daqui. A consulta deles pergunta à SEFAZ na hora.
        if (request.PendingProviderId.Length > 0)
        {
            return NoteRef.Parse(request.PendingProviderId) is { } pending
                ? Read(await SendAsync(HttpMethod.Get, pending.Path, pending.Cnpj, null, null, cancellationToken), pending.Type, pending.Cnpj)
                : Error.Upstream(ErrorCode, "A nota pendente não é do provedor atual.");
        }

        var online = request.Order.Origin != "pdv";
        if ((online ? OnlineProblem(request) : CounterProblem(request)) is { } problem)
        {
            return Rejected(problem);
        }

        if (request.Issuer.Regime is not ("simples" or "mei"))
        {
            return Rejected("Por enquanto só emitimos para loja no Simples Nacional ou MEI: o regime normal exige alíquotas que o cadastro de produtos ainda não tem.");
        }

        var synced = await SyncEmitterAsync(request, cancellationToken);
        if (synced is not null)
        {
            return synced;
        }

        var cnpj = request.Issuer.Cnpj;
        var reply = await SendAsync(HttpMethod.Post, request.DocType, cnpj, JsonContent.Create(Note(request, online), options: Json), request.IdempotencyKey, cancellationToken);
        if (reply.Code == "sem_certificado")
        {
            emitters.Forget(cnpj); // apagaram o certificado no painel deles: a próxima tentativa envia de novo
        }

        return Read(reply, request.DocType, cnpj);
    }

    /// <summary>Notas que o crédito da plataforma ainda paga; null = o provedor não disse.</summary>
    public async Task<int?> CreditsAsync(CancellationToken cancellationToken)
    {
        var reply = await SendAsync(HttpMethod.Get, "saldo", null, null, null, cancellationToken);
        return reply.IsSuccess && int.TryParse(Text(reply.Body, "notas_disponiveis"), NumberStyles.None, CultureInfo.InvariantCulture, out var notes) ? notes : null;
    }

    private static string? CounterProblem(FiscalEmitRequest request) => request.DocType == FiscalDocTypes.Nfce
        ? null
        : "Nota com CNPJ do comprador no balcão (NF-e) ainda não está disponível. Emita sem CNPJ ou fale com o contador.";

    private string? OnlineProblem(FiscalEmitRequest request)
    {
        if (!EmitsOnlineOrders || request.DocType != FiscalDocTypes.Nfe)
        {
            return "Pedido online precisa de NF-e, que ainda não está disponível. A NFC-e vale só para a venda no balcão.";
        }

        return request.Order.Buyer switch
        {
            null or { Document.Length: not (11 or 14) } => "O pedido não tem o CPF ou CNPJ de quem comprou. Peça a nota ao contador.",
            { Address: null } => "Pedido para retirada não tem o endereço que a NF-e exige. Peça a nota ao contador.",
            // O CFOP do produto é o de venda dentro do estado: outra UF pede outro CFOP, que só o contador define.
            { Address.State: var state } when !string.Equals(state.Trim(), request.Issuer.Address.State.Trim(), StringComparison.OrdinalIgnoreCase) =>
                "Venda para outro estado ainda não é emitida por aqui: o CFOP é diferente. Peça a nota ao contador.",
            { Address: var address } when IbgeCities.CodeOf(address.City, address.State) is null => $"Cidade não encontrada no cadastro do IBGE: {address.City}/{address.State}.",
            _ => null,
        };
    }

    public async Task<Result<string>> GetXmlAsync(string providerId, CancellationToken cancellationToken)
    {
        var file = await DownloadAsync(providerId, "xml", cancellationToken);
        return file.IsFailure ? file.Error : Encoding.UTF8.GetString(file.Value).TrimStart('\uFEFF');
    }

    public async Task<Result<string>> GetCancellationXmlAsync(string providerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        if (NoteRef.Parse(providerId) is not { } note)
        {
            return Error.Upstream(ErrorCode, "Esta nota não foi emitida pelo provedor atual.");
        }

        var reply = await SendAsync(HttpMethod.Get, $"{note.Path}/eventos", note.Cnpj, null, null, cancellationToken);
        if (!reply.IsSuccess || Property(reply.Body, "eventos") is not { ValueKind: JsonValueKind.Array } events)
        {
            return Problem(reply);
        }

        // Uma tentativa recusada também fica na lista: só vale o evento registrado.
        var id = events.EnumerateArray().Where(e => Text(e, "tipo") == "cancelamento" && Text(e, "status") == "registrado").Select(e => Text(e, "id")).LastOrDefault();
        if (string.IsNullOrEmpty(id))
        {
            return Error.Upstream(ErrorCode, "O provedor ainda não registrou o evento de cancelamento.");
        }

        var file = await DownloadAsync(providerId, $"eventos/{Uri.EscapeDataString(id)}/xml", cancellationToken);
        return file.IsFailure ? file.Error : Encoding.UTF8.GetString(file.Value).TrimStart('\uFEFF');
    }

    public Task<Result<byte[]>> GetDanfeAsync(string providerId, CancellationToken cancellationToken) => DownloadAsync(providerId, "pdf", cancellationToken);

    public async Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        if (NoteRef.Parse(providerId) is not { } note)
        {
            return Error.Upstream(ErrorCode, "Esta nota não foi emitida pelo provedor atual.");
        }

        // Sem chave: cancelar nota já cancelada devolve 200, e uma recusa não pode ficar presa a uma chave.
        var body = JsonContent.Create(new { justificativa = reason.Length > 255 ? reason[..255] : reason });
        var reply = await SendAsync(HttpMethod.Post, $"{note.Path}/cancelar", note.Cnpj, body, null, cancellationToken);
        return reply.IsSuccess && Text(Property(reply.Body, "documento"), "status") == "cancelada"
            ? Result.Success()
            : Error.Upstream(ErrorCode, reply.Message ?? "O provedor fiscal não confirmou o cancelamento.");
    }

    /// <summary>Cadastra empresa, certificado, inscrição, regime e CSC quando algo mudou. Null = pronto para emitir.</summary>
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

        // Conferido ANTES de enviar: uma loja não pode mexer na empresa de outra.
        if (certificateCnpj != issuer.Cnpj)
        {
            return Rejected("O certificado A1 é de outro CNPJ, diferente do informado no perfil fiscal.");
        }

        var company = await CompanyAsync(issuer.Cnpj, cancellationToken);
        if (company.IsFailure)
        {
            return company.Error;
        }

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(certificate), "certificado", "certificado.pfx" },
            { new StringContent(issuer.CertificatePassword), "senha" },
            { new StringContent(issuer.Cnpj), "cnpj_esperado" },
        };
        var uploaded = await SendAsync(HttpMethod.Post, "certificado", company.Value, form, null, cancellationToken);
        if (!uploaded.IsSuccess)
        {
            return Failure(uploaded);
        }

        var production = request.Environment == FiscalEnvironments.Producao;
        var emitter = JsonContent.Create(
            new
            {
                ie = issuer.InscricaoEstadual,
                crt = issuer.Regime == "mei" ? "4" : "1",
                csc_id = production ? issuer.CscId : null,
                csc = production ? issuer.Csc : null,
                csc_homologacao_id = production ? null : issuer.CscId,
                csc_homologacao = production ? null : issuer.Csc,
                series = production ? Series(issuer.Numbering) : null,
            },
            options: Json);
        var saved = await SendAsync(HttpMethod.Put, "emitente", company.Value, emitter, null, cancellationToken);
        if (!saved.IsSuccess)
        {
            return Failure(saved);
        }

        emitters.Remember(issuer.Cnpj, fingerprint);
        return null;
    }

    /// <summary>
    /// Séries com o número de onde continuar; null = nada informado. O número é só o piso deles: reenviar o mesmo depois de emitir não
    /// volta a contagem. Vale só em produção, porque a homologação numera à parte.
    /// </summary>
    private static object[]? Series(FiscalNumbering numbering)
    {
        var series = new[] { (Model: "nfce", Series: numbering.NfceSeries, Next: numbering.NfceNextNumber), (Model: "nfe", Series: numbering.NfeSeries, Next: numbering.NfeNextNumber) }
            .Where(s => s.Next > 0)
            .Select(object (s) => new { modelo = s.Model, ambiente = "producao", serie = s.Series, proximo = s.Next, padrao = true })
            .ToArray();
        return series.Length > 0 ? series : null;
    }

    /// <summary>
    /// Id da empresa na nossa conta, criada se faltar. O CNPJ só entra nela com o certificado; até lá quem a identifica é o apelido, para
    /// uma falha no meio não criar outra a cada tentativa (a conta tem limite de empresas).
    /// </summary>
    private async Task<Result<string>> CompanyAsync(string cnpj, CancellationToken cancellationToken)
    {
        var found = await SendAsync(HttpMethod.Get, $"empresas?limite=100&busca={cnpj}", null, null, null, cancellationToken);
        if (!found.IsSuccess || Property(found.Body, "empresas") is not { ValueKind: JsonValueKind.Array } companies)
        {
            return Problem(found);
        }

        var name = $"floruna-{cnpj}";
        foreach (var match in (Func<JsonElement, bool>[])[c => Text(c, "cnpj") == cnpj, c => Text(c, "apelido") == name])
        {
            if (companies.EnumerateArray().Where(match).Select(c => Text(c, "id")).FirstOrDefault(id => id.Length > 0) is { } id)
            {
                return id;
            }
        }

        var created = await SendAsync(HttpMethod.Post, "empresas", null, JsonContent.Create(new { apelido = name }), null, cancellationToken);
        return created.IsSuccess && Text(Property(created.Body, "empresa"), "id") is { Length: > 0 } createdId ? createdId : Problem(created);
    }

    private static object Note(FiscalEmitRequest request, bool online)
    {
        var order = request.Order;
        var weights = order.Items.Select(i => i.UnitPrice * i.Quantity).ToList();
        var discounts = Prorate(order.Discount, weights);
        var others = Prorate(order.GiftCardFee, weights);
        var freight = Prorate(order.DeliveryFee, weights);
        var payments = order.Payments.Where(p => p.Amount > 0).Select(p => Payment(p, order.PaidViaGateway)).ToList();
        if (order.Cashback > 0)
        {
            payments.Add(new { forma = "cashback", valor = Reais(order.Cashback) }); // é forma de pagamento, não desconto
        }

        return new
        {
            ambiente = request.Environment == FiscalEnvironments.Producao ? "producao" : "homologacao",
            natureza_operacao = "Venda ao consumidor",
            tipo = "saida",
            finalidade = "normal",
            consumidor_final = true,
            presenca = online ? 2 : 1,
            destinatario = online ? Recipient(request) : null,
            transporte = online ? new { modalidade_frete = 0 } : null, // a entrega é por conta da loja
            itens = order.Items.Select((item, index) => new
            {
                codigo = item.Code,
                descricao = item.Description.Length > 120 ? item.Description[..120] : item.Description,
                ncm = item.Ncm,
                cest = string.IsNullOrWhiteSpace(item.Cest) ? null : item.Cest,
                cfop = item.Cfop,
                unidade = item.Unidade.ToUpperInvariant(),
                quantidade = item.Quantity,
                valor_unitario = Reais(item.UnitPrice),
                desconto = discounts[index] > 0 ? Reais(discounts[index]) : (decimal?)null,
                frete = freight[index] > 0 ? Reais(freight[index]) : (decimal?)null,
                outras_despesas = others[index] > 0 ? Reais(others[index]) : (decimal?)null,
                icms = new { orig = int.TryParse(item.Origem, NumberStyles.None, CultureInfo.InvariantCulture, out var origin) ? origin : 0, CSOSN = item.Csosn },
            }),
            pagamentos = payments,
        };
    }

    /// <summary>Quem compra é o destinatário, mesmo no presente; o endereço é o da entrega (docs/plano-fiscal.md, etapa 3).</summary>
    private static object Recipient(FiscalEmitRequest request)
    {
        var buyer = request.Order.Buyer!;
        var address = buyer.Address!;
        return new
        {
            cpf = buyer.Document.Length == 11 ? buyer.Document : null,
            cnpj = buyer.Document.Length == 14 ? buyer.Document : null,
            // Fora de produção a SEFAZ exige este nome no lugar do comprador.
            nome = request.Environment == FiscalEnvironments.Producao ? Cut(buyer.Name) : "NF-E EMITIDA EM AMBIENTE DE HOMOLOGACAO - SEM VALOR FISCAL",
            ind_ie = 9, // consumidor final, não contribuinte
            endereco = new
            {
                logradouro = Cut(address.Street),
                numero = Cut(address.Number),
                complemento = string.IsNullOrWhiteSpace(address.Complement) ? null : Cut(address.Complement),
                bairro = Cut(address.Neighborhood),
                codigo_municipio = IbgeCities.CodeOf(address.City, address.State),
                municipio = Cut(address.City),
                uf = address.State.Trim().ToUpperInvariant(),
                cep = new string([.. address.ZipCode.Where(char.IsAsciiDigit)]),
            },
        };
    }

    private static string Cut(string value) => value.Trim() is { Length: > 60 } text ? text[..60].TrimEnd() : value.Trim();

    private static object Payment(FiscalPayment payment, bool viaGateway) => payment.Method switch
    {
        "dinheiro" => new { forma = "dinheiro", valor = Reais(payment.Amount) },
        "pix" => new { forma = viaGateway ? "pix" : "pix_estatico", valor = Reais(payment.Amount) }, // estático: chave da loja, conferido à mão
        "cartao_debito" or "cartao_credito" => new { forma = payment.Method, valor = Reais(payment.Amount), cartao = new { integracao = 2 } }, // maquininha avulsa
        _ => new { forma = "outros", valor = Reais(payment.Amount), descricao = "Outra forma" },
    };

    /// <summary>Divide um valor pelos itens na proporção do preço, sem perder nem inventar centavo: a nota precisa fechar com o total.</summary>
    internal static IReadOnlyList<long> Prorate(long amount, IReadOnlyList<long> weights)
    {
        var parts = new long[weights.Count];
        long accumulated = 0, given = 0;
        var total = weights.Sum();
        for (var i = 0; i < parts.Length && total > 0; i++)
        {
            accumulated += weights[i];
            var target = (long)((decimal)amount * accumulated / total);
            parts[i] = target - given;
            given = target;
        }

        return parts;
    }

    private static Result<FiscalEmitResult> Read(Reply reply, string type, string cnpj)
    {
        var note = Property(reply.Body, "documento");
        var id = Text(note, "id") is { Length: > 0 } raw ? new NoteRef(type, cnpj, raw).ToString() : string.Empty;
        switch (Text(note, "status"))
        {
            case "autorizada" when id.Length > 0:
                // Sem link público: o PDF e o XML exigem a chave da API e saem pelo nosso servidor.
                return new FiscalEmitResult(id, "authorized", Text(note, "chave"), Text(note, "numero"), Text(note, "serie"), Text(note, "protocolo"), "", "", "");
            case "enviando" or "pendente" when id.Length > 0:
                return new FiscalEmitResult(id, "processing", "", "", "", "", "", "", "");
            case "rejeitada" or "denegada":
                return Rejected(Text(note, "motivo") is { Length: > 0 } reason ? reason : reply.Message ?? "Documento rejeitado pela SEFAZ.");
            default:
                return reply.IsSuccess ? Error.Upstream(ErrorCode, "O provedor respondeu sem dizer se a nota saiu.") : Failure(reply);
        }
    }

    /// <summary>Dados errados são resposta final; o resto é passageiro ou da plataforma, e a fila repete com a mesma chave.</summary>
    private static Result<FiscalEmitResult> Failure(Reply reply) =>
        reply.Status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity || NeedsPerson.Contains(reply.Code)
            ? Rejected(reply.Message ?? "O provedor fiscal recusou os dados da nota.")
            : Problem(reply);

    private static Error Problem(Reply reply) => Error.Upstream(ErrorCode, reply.Status switch
    {
        HttpStatusCode.PaymentRequired => "A emissão está pausada por falta de saldo no provedor fiscal. Avise o suporte da plataforma.",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "O provedor fiscal recusou a credencial da plataforma. Avise o suporte.",
        _ => reply.Message ?? "O provedor fiscal não respondeu.",
    });

    private async Task<Result<byte[]>> DownloadAsync(string providerId, string kind, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ProviderToken))
        {
            return NotConfigured();
        }

        if (NoteRef.Parse(providerId) is not { } note)
        {
            return Error.Upstream(ErrorCode, "Esta nota não foi emitida pelo provedor atual.");
        }

        using var request = Build(HttpMethod.Get, $"{note.Path}/{kind}", note.Cnpj);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return response.IsSuccessStatusCode && content.Length > 0
                ? content
                : Error.Upstream(ErrorCode, "O provedor fiscal não devolveu o arquivo da nota. Tente de novo.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Error.Upstream(ErrorCode, "O provedor fiscal não respondeu.");
        }
    }

    private HttpRequestMessage Build(HttpMethod method, string path, string? company)
    {
        var root = string.IsNullOrWhiteSpace(options.Value.ProviderUrl) ? DefaultUrl : options.Value.ProviderUrl.TrimEnd('/');
        var request = new HttpRequestMessage(method, $"{root}/v1/{path}");
        request.Headers.Authorization = new("Bearer", options.Value.ProviderToken);
        if (company is not null)
        {
            request.Headers.Add("X-Empresa-Id", company);
        }

        return request;
    }

    private async Task<Reply> SendAsync(HttpMethod method, string path, string? company, HttpContent? content, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var request = Build(method, path, company);
        request.Content = content;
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

            // 2xx sem objeto JSON não diz se a nota saiu: conta como falha, nunca como recusa.
            return new Reply(
                response.IsSuccessStatusCode && body.ValueKind == JsonValueKind.Object, response.StatusCode, body, Text(body, "error"),
                Text(body, "detail") is { Length: > 0 } detail ? detail : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new Reply(false, null, default, string.Empty, null);
        }
    }

    /// <summary>CNPJ do titular no certificado ICP-Brasil: fica no nome comum, "RAZAO SOCIAL:CNPJ".</summary>
    private static bool TryReadCnpj(byte[] pfx, string password, out string cnpj)
    {
        cnpj = string.Empty;
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.EphemeralKeySet);
            var name = certificate.GetNameInfo(X509NameType.SimpleName, false);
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

    private static JsonElement Property(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

    private static string Text(JsonElement body, string name) => Property(body, name) is var value && value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    } is { } text ? text : string.Empty;

    /// <summary><c>Status</c> nulo = a resposta não chegou.</summary>
    private sealed record Reply(bool IsSuccess, HttpStatusCode? Status, JsonElement Body, string Code, string? Message);

    private sealed record NoteRef(string Type, string Cnpj, string Id)
    {
        public string Path => $"{Type}/{Uri.EscapeDataString(Id)}";

        public static NoteRef? Parse(string value) =>
            value.Split(':', 3) is ["nfce" or "nfe", { Length: 14 }, { Length: > 0 }] parts ? new NoteRef(parts[0], parts[1], parts[2]) : null;

        public override string ToString() => $"{Type}:{Cnpj}:{Id}";
    }
}
