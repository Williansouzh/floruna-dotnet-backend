using Floruna.Domain.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Application.Shipping;

/// <summary>Credenciais e endereços do app da PLATAFORMA no Melhor Envio (um app para todas as lojas; cada loja autoriza a conta dela).</summary>
public sealed class MelhorEnvioSettings
{
    public const string SectionName = "MelhorEnvio";

    public const string Sandbox = "sandbox";

    public const string Production = "production";

    /// <summary><c>sandbox</c> ou <c>production</c>.</summary>
    public string Environment { get; set; } = Sandbox;

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Precisa ser IGUAL à URL cadastrada no app do Melhor Envio (senão ele responde "Client invalid").</summary>
    public string RedirectUri { get; set; } = string.Empty;

    /// <summary>Para onde a loja volta depois de autorizar, relativo ao endereço dela. <c>{status}</c> vira <c>connected</c> ou <c>error</c>.</summary>
    public string ReturnPath { get; set; } = "/admin/configuracoes?melhorenvio={status}";

    /// <summary>O Melhor Envio exige um User-Agent com o nome do app e um contato técnico.</summary>
    public string UserAgent { get; set; } = "Floruna (contato@floruna.com.br)";

    public bool IsConfigured => ClientId.Length > 0 && ClientSecret.Length > 0 && RedirectUri.Length > 0;
}

public sealed record MelhorEnvioTokens(string AccessToken, string RefreshToken, DateTimeOffset AccessExpiresAt, DateTimeOffset RefreshExpiresAt);

/// <summary>Uma tarifa devolvida pelo cálculo. <c>Error</c> preenchido = a transportadora não atende esse envio.</summary>
public sealed record MelhorEnvioRate(string ServiceId, string ServiceName, string Carrier, long PriceCents, int Days, string? Error);

public sealed record MelhorEnvioCalculation(string FromZip, string ToZip, ShippingPackage Package, long InsuranceCents);

/// <summary>Remetente ou destinatário da etiqueta. <c>IsCompany</c> = o documento é CNPJ (a API separa <c>document</c> de <c>company_document</c>).</summary>
public sealed record MelhorEnvioParty(
    string Name, string Document, bool IsCompany, string Email, string Phone, string Street, string Number, string Complement,
    string District, string City, string StateAbbr, string PostalCode);

/// <summary>Item da declaração de conteúdo: o que está na caixa, com o valor unitário em centavos.</summary>
public sealed record MelhorEnvioProduct(string Name, int Quantity, long UnitPriceCents);

/// <summary>Um envio para o carrinho do Melhor Envio. <c>InvoiceKey</c> só vale para envio comercial (NF-e); sem ela vai como declaração de conteúdo.</summary>
public sealed record MelhorEnvioShipment(
    string ServiceId, MelhorEnvioParty From, MelhorEnvioParty To, IReadOnlyList<MelhorEnvioProduct> Products, ShippingPackage Package,
    long InsuranceCents, bool NonCommercial, string? InvoiceKey, string Reference);

/// <summary>Valor segurado. Envio não comercial (declaração de conteúdo) aceita no máximo R$ 100,00 (E-CRT-0001); acima disso o carrinho é recusado.</summary>
public static class MelhorEnvioInsurance
{
    public const long NonCommercialLimitCents = 10_000;

    public static long Declared(long subtotalCents, bool nonCommercial) => nonCommercial ? Math.Min(subtotalCents, NonCommercialLimitCents) : subtotalCents;
}

public sealed record MelhorEnvioCartItem(string Id, string Protocol, long PriceCents);

/// <summary><c>Status</c> como o Melhor Envio informa (<c>released</c>, <c>posted</c>, <c>delivered</c>...); <c>TrackingCode</c> vazio enquanto a transportadora não emitiu.</summary>
public sealed record MelhorEnvioTracking(string Status, string TrackingCode);

/// <summary>
/// Porta do Melhor Envio. Erros: <c>Unauthorized</c> = token recusado (renovar/reautorizar);
/// <c>Upstream</c>/<c>Unavailable</c> = o serviço falhou ou não respondeu (entra a contingência).
/// </summary>
public interface IMelhorEnvioClient
{
    string AuthorizeUrl(string state);

    Task<Result<MelhorEnvioTokens>> ExchangeCodeAsync(string code, CancellationToken cancellationToken);

    Task<Result<MelhorEnvioTokens>> RefreshAsync(string refreshToken, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<MelhorEnvioRate>>> CalculateAsync(string accessToken, MelhorEnvioCalculation calculation, CancellationToken cancellationToken);

    /// <summary>Passo 1 da etiqueta: põe o envio no carrinho (ainda sem cobrar). Recusa de dados = <c>Conflict</c> com a mensagem do Melhor Envio.</summary>
    Task<Result<MelhorEnvioCartItem>> AddToCartAsync(string accessToken, MelhorEnvioShipment shipment, CancellationToken cancellationToken);

    /// <summary>Passo 2: paga com o SALDO da carteira do lojista. Saldo insuficiente = <c>Conflict</c>.</summary>
    Task<Result> CheckoutAsync(string accessToken, string cartItemId, CancellationToken cancellationToken);

    /// <summary>Passo 3: gera a etiqueta (a transportadora emite o rastreio).</summary>
    Task<Result> GenerateAsync(string accessToken, string cartItemId, CancellationToken cancellationToken);

    /// <summary>Endereço da página de impressão da etiqueta.</summary>
    Task<Result<string>> PrintAsync(string accessToken, string cartItemId, CancellationToken cancellationToken);

    Task<Result<MelhorEnvioTracking>> TrackAsync(string accessToken, string cartItemId, CancellationToken cancellationToken);

    /// <summary>Cancela a etiqueta (com reembolso do saldo, se aprovado). Recusado depois da coleta pela transportadora.</summary>
    Task<Result> CancelAsync(string accessToken, string cartItemId, CancellationToken cancellationToken);
}

/// <summary>Cache das tarifas por origem, destino, embalagem e seguro. O checkout cota a cada mudança de CEP: sem cache, cada digitação vira uma chamada externa.</summary>
public interface IShippingRateCache
{
    bool TryGet(string key, out IReadOnlyList<MelhorEnvioRate> rates);

    void Set(string key, IReadOnlyList<MelhorEnvioRate> rates, TimeSpan ttl);
}

public static class ShippingConnectionErrors
{
    public static readonly Error NotConfigured = Error.Unavailable("SHIPPING_NOT_CONFIGURED", "A integração com o Melhor Envio ainda não está configurada na plataforma.");

    public static readonly Error PlanRequired = Error.Forbidden("PLAN_UPGRADE_REQUIRED", "Cotação de frete e etiquetas estão disponíveis no plano Profissional.");

    public static readonly Error NotConnected = Error.Conflict("SHIPPING_NOT_CONNECTED", "Conecte a conta do Melhor Envio.");
}
