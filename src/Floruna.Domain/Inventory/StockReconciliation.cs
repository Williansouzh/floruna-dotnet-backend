using Floruna.Domain.Catalog;
using Floruna.SharedKernel;

namespace Floruna.Domain.Inventory;

public enum ReconciliationRunState
{
    Pending,
    Running,
    Completed,
    Failed,
}

public enum ReconciliationTrigger
{
    User,
    Schedule,
}

/// <summary>
/// Contra o que o saldo do item (<see cref="StockItem.OnHand"/>) foi comparado: <c>Ledger</c> é a soma dos movimentos;
/// <c>Lots</c> é a soma do que resta nos lotes (só para quem já recebeu algum lote).
/// </summary>
public enum StockDiscrepancyKind
{
    Ledger,
    Lots,
}

/// <summary>Leitura de um item para a conferência: o saldo e as duas fontes que deveriam bater com ele.</summary>
public sealed record StockItemSnapshot(ProductId ProductId, int OnHand, int LedgerSum, int LotsReceived, int LotsRemaining);

/// <summary>
/// Conferência de estoque (D-011 do Nest). Compara e registra, <b>nunca corrige</b>: reparo de saldo é decisão de
/// negócio, não efeito colateral de um endpoint.
/// </summary>
public sealed class StockReconciliationRun : Entity<Guid>, ITenantOwned
{
    private StockReconciliationRun()
        : base(Guid.Empty)
    {
        RequestedBy = string.Empty;
        LastError = string.Empty;
    }

    private StockReconciliationRun(TenantId tenantId, ReconciliationTrigger trigger, string requestedBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Trigger = trigger;
        RequestedBy = requestedBy;
        LastError = string.Empty;
        State = ReconciliationRunState.Pending;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public ReconciliationRunState State { get; private set; }

    public ReconciliationTrigger Trigger { get; private set; }

    /// <summary>Id de quem pediu; vazio quando é agendada.</summary>
    public string RequestedBy { get; private set; }

    public int ItemsChecked { get; private set; }

    public int DiscrepanciesFound { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public string LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static StockReconciliationRun Request(TenantId tenantId, ReconciliationTrigger trigger, string requestedBy, DateTimeOffset now) =>
        new(tenantId, trigger, requestedBy, now);

    /// <summary>Compara cada item com as fontes e devolve as diferenças. Leitura pura: nada aqui escreve saldo.</summary>
    public IReadOnlyList<StockDiscrepancy> Run(IReadOnlyList<StockItemSnapshot> items, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(items);
        State = ReconciliationRunState.Running;
        Attempts++;
        StartedAt = now;

        var found = new List<StockDiscrepancy>();
        foreach (var item in items)
        {
            if (item.LedgerSum != item.OnHand)
            {
                found.Add(new StockDiscrepancy(TenantId, Id, item.ProductId, StockDiscrepancyKind.Ledger, item.LedgerSum, item.OnHand, now));
            }

            // Produto que nunca recebeu lote não é divergência de lote: é ausência dele.
            if (item.LotsReceived > 0 && item.LotsRemaining != item.OnHand)
            {
                found.Add(new StockDiscrepancy(TenantId, Id, item.ProductId, StockDiscrepancyKind.Lots, item.LotsRemaining, item.OnHand, now));
            }
        }

        ItemsChecked = items.Count;
        DiscrepanciesFound = found.Count;
        State = ReconciliationRunState.Completed;
        FinishedAt = now;
        UpdatedAt = now;
        return found;
    }
}

/// <summary>Uma diferença encontrada por uma conferência. Registro, não correção.</summary>
public sealed class StockDiscrepancy : Entity<Guid>, ITenantOwned
{
    private StockDiscrepancy()
        : base(Guid.Empty)
    {
    }

    internal StockDiscrepancy(TenantId tenantId, Guid runId, ProductId productId, StockDiscrepancyKind kind, int expected, int actual, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        RunId = runId;
        ProductId = productId;
        Kind = kind;
        Expected = expected;
        Actual = actual;
        Delta = actual - expected;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid RunId { get; private set; }

    public ProductId ProductId { get; private set; }

    public StockDiscrepancyKind Kind { get; private set; }

    /// <summary>O que a fonte comparada diz.</summary>
    public int Expected { get; private set; }

    /// <summary>O saldo do item.</summary>
    public int Actual { get; private set; }

    /// <summary><c>Actual - Expected</c>: positivo é sobra no saldo.</summary>
    public int Delta { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

public static class StockReconciliationErrors
{
    public static readonly Error RunNotFound = Error.NotFound("NOT_FOUND", "Conferência não encontrada.");
}

public interface IStockReconciliationRepository
{
    void Add(StockReconciliationRun run);

    void AddRange(IEnumerable<StockDiscrepancy> discrepancies);

    Task<StockReconciliationRun?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<StockReconciliationRun>> LatestAsync(int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<StockDiscrepancy>> DiscrepanciesAsync(Guid runId, int limit, CancellationToken cancellationToken);

    /// <summary>Saldo, soma do razão e soma dos lotes de cada item da loja, numa leitura só.</summary>
    Task<IReadOnlyList<StockItemSnapshot>> SnapshotAsync(CancellationToken cancellationToken);
}
