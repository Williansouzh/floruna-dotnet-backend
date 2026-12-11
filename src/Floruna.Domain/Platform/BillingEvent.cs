using Floruna.SharedKernel;

namespace Floruna.Domain.Platform;

/// <summary>Tipos do histórico de cobrança (o valor serializado é o mesmo do Nest).</summary>
public enum BillingEventType
{
    SubscriptionActivated = 0,
    PaymentRecovered = 1,
    PaymentFailed = 2,
    SubscriptionCanceled = 3,
    Downgraded = 4,
}

/// <summary>
/// Linha do histórico de cobrança da assinatura do SaaS: ledger append-only do que já processamos
/// (webhook, cancelamento, cobrança). É o "histórico de pagamentos" da página Plano.
/// </summary>
public sealed class BillingEvent : Entity<Guid>, ITenantOwned
{
    private BillingEvent()
        : base(Guid.Empty)
    {
    }

    private BillingEvent(TenantId tenantId, BillingEventType type, long? amountCents, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Type = type;
        AmountCents = amountCents;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public BillingEventType Type { get; private set; }

    /// <summary>Valor em centavos, quando o evento envolve dinheiro (ativação/cobrança).</summary>
    public long? AmountCents { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static BillingEvent Record(TenantId tenantId, BillingEventType type, long? amountCents, DateTimeOffset now) =>
        new(tenantId, type, amountCents, now);
}

public interface IBillingEventRepository
{
    void Add(BillingEvent entry);

    /// <summary>Mais recentes primeiro (loja atual).</summary>
    Task<IReadOnlyList<BillingEvent>> ListRecentAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>Contador de armazenamento de imagens da loja. Semeado uma vez com o uso real medido pelo BFF.</summary>
public sealed class StorageUsage : Entity<Guid>, ITenantOwned
{
    private StorageUsage()
        : base(Guid.Empty)
    {
    }

    private StorageUsage(TenantId tenantId, long usedBytes, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        UsedBytes = usedBytes;
        Initialized = true;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public long UsedBytes { get; private set; }

    public bool Initialized { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static StorageUsage Seed(TenantId tenantId, long usedBytes, DateTimeOffset now) => new(tenantId, Math.Max(0, usedBytes), now);
}

public enum StorageReserveStatus
{
    Ok = 0,
    NeedsInit = 1,
    Exceeded = 2,
}

/// <summary>Contador atômico de uso de storage da loja atual: uploads concorrentes não furam a cota.</summary>
public interface IStorageUsageStore
{
    /// <summary>Reserva <paramref name="bytes"/> contra a cota, atomicamente.</summary>
    Task<(StorageReserveStatus Status, long UsedBytes)> ReserveAsync(long bytes, long quotaBytes, long? seedUsedBytes, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Devolve bytes (rollback quando a escrita falha DEPOIS da reserva). Nunca desce abaixo de zero.</summary>
    Task<long> ReleaseAsync(long bytes, DateTimeOffset now, CancellationToken cancellationToken);
}
