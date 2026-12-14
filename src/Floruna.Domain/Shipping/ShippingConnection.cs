using Floruna.SharedKernel;

namespace Floruna.Domain.Shipping;

public static class ShippingConnectionStates
{
    public const string Connected = "connected";

    /// <summary>O Melhor Envio recusou a renovação (a loja revogou o acesso ou o token expirou): precisa autorizar de novo.</summary>
    public const string NeedsReauth = "needs_reauth";
}

/// <summary>
/// Conexão da loja com a conta dela no Melhor Envio (OAuth). Uma por loja. Os tokens ficam CIFRADOS, um contexto por campo,
/// e nunca saem na API. A configuração (origem, embalagem...) vive em <see cref="ShippingSettings"/>: segredo e preferência têm ciclos diferentes.
/// </summary>
public sealed class ShippingConnection : Entity<Guid>, ITenantOwned
{
    private ShippingConnection()
        : this(Guid.Empty)
    {
    }

    private ShippingConnection(Guid id)
        : base(id)
    {
        Environment = Status = AccessTokenEncrypted = RefreshTokenEncrypted = string.Empty;
    }

    private ShippingConnection(TenantId tenantId, string environment, DateTimeOffset now)
        : this(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Environment = environment;
        ConnectedAt = now;
    }

    public TenantId TenantId { get; private set; }

    /// <summary><c>sandbox</c> ou <c>production</c>: token de um ambiente não vale no outro.</summary>
    public string Environment { get; private set; }

    public string Status { get; private set; }

    public string AccessTokenEncrypted { get; private set; }

    public string RefreshTokenEncrypted { get; private set; }

    public DateTimeOffset AccessExpiresAt { get; private set; }

    public DateTimeOffset RefreshExpiresAt { get; private set; }

    public DateTimeOffset ConnectedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsUsable => Status == ShippingConnectionStates.Connected && AccessTokenEncrypted.Length > 0;

    public static ShippingConnection Create(TenantId tenantId, string environment, string accessEncrypted, string refreshEncrypted, DateTimeOffset accessExpiresAt, DateTimeOffset refreshExpiresAt, DateTimeOffset now)
    {
        var connection = new ShippingConnection(tenantId, environment, now);
        connection.Rotate(accessEncrypted, refreshEncrypted, accessExpiresAt, refreshExpiresAt, now);
        return connection;
    }

    /// <summary>Guarda um par de tokens novo (conexão nova, reautorização ou renovação).</summary>
    public void Rotate(string accessEncrypted, string refreshEncrypted, DateTimeOffset accessExpiresAt, DateTimeOffset refreshExpiresAt, DateTimeOffset now)
    {
        AccessTokenEncrypted = accessEncrypted;
        RefreshTokenEncrypted = refreshEncrypted;
        AccessExpiresAt = accessExpiresAt;
        RefreshExpiresAt = refreshExpiresAt;
        Status = ShippingConnectionStates.Connected;
        UpdatedAt = now;
    }

    /// <summary>Esquece os tokens (não servem mais) e marca que falta autorizar de novo.</summary>
    public void MarkNeedsReauth(DateTimeOffset now)
    {
        AccessTokenEncrypted = string.Empty;
        RefreshTokenEncrypted = string.Empty;
        Status = ShippingConnectionStates.NeedsReauth;
        UpdatedAt = now;
    }

    /// <summary>Troca de ambiente da plataforma (sandbox → produção): o token antigo não vale mais.</summary>
    public void ChangeEnvironment(string environment, DateTimeOffset now)
    {
        Environment = environment;
        MarkNeedsReauth(now);
    }
}

public interface IShippingConnectionRepository
{
    /// <summary>Conexão da loja atual, rastreada (null = nunca conectou).</summary>
    Task<ShippingConnection?> GetAsync(CancellationToken cancellationToken);

    void Add(ShippingConnection connection);

    void Remove(ShippingConnection connection);

    /// <summary>Relê os valores do banco (outra requisição pode ter renovado o token).</summary>
    Task ReloadAsync(ShippingConnection connection, CancellationToken cancellationToken);
}

/// <summary>Uma opção de envio cotada, já com o prazo de produção da loja somado.</summary>
/// <param name="ServiceId">ID do serviço no Melhor Envio (guardado no pedido).</param>
/// <param name="CarrierDays">Prazo da transportadora em dias úteis.</param>
/// <param name="EstimatedDays">Prazo mostrado ao comprador: transportadora + produção.</param>
public sealed record ShippingOption(string ServiceId, string Name, string Carrier, long PriceCents, int CarrierDays, int EstimatedDays);
