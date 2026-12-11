using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Inventory;
using Floruna.SharedKernel;

namespace Floruna.Application.Inventory;

/// <summary>Uma conferência no formato do Nest. <c>cursor</c> e <c>leaseUntil</c> existem lá pela varredura em lotes; aqui ficam null.</summary>
public sealed record StockReconciliationRunResponse(
    string Id, string State, string Trigger, string RequestedBy, string? Cursor, int ItemsChecked, int DiscrepanciesFound, int Attempts,
    string? LeaseUntil, string? StartedAt, string? FinishedAt, string LastError, string CreatedAt, string UpdatedAt)
{
    public static StockReconciliationRunResponse From(StockReconciliationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new(run.Id.ToString(), run.State.ToString().ToLowerInvariant(), run.Trigger.ToString().ToLowerInvariant(), run.RequestedBy, null,
            run.ItemsChecked, run.DiscrepanciesFound, run.Attempts, null, Iso(run.StartedAt), Iso(run.FinishedAt), run.LastError,
            CatalogMapping.Iso(run.CreatedAt), CatalogMapping.Iso(run.UpdatedAt));
    }

    private static string? Iso(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

/// <summary>
/// Uma diferença no formato do Nest. No .NET o item de estoque É o produto (não há itens nem locais separados), então
/// <c>inventoryItemId</c> repete o <c>productId</c> e <c>locationId</c> é null.
/// </summary>
public sealed record StockDiscrepancyResponse(
    string Id, string RunId, string InventoryItemId, string? LocationId, string ProductId, string Kind, int Expected, int Actual, int Delta, string CreatedAt)
{
    public static StockDiscrepancyResponse From(StockDiscrepancy d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var productId = d.ProductId.Value.ToString();
        return new(d.Id.ToString(), d.RunId.ToString(), productId, null, productId, d.Kind.ToString().ToLowerInvariant(), d.Expected, d.Actual, d.Delta,
            CatalogMapping.Iso(d.CreatedAt));
    }
}

public sealed record StockReconciliationRunEnvelope(StockReconciliationRunResponse StockReconciliationRun);

public sealed record StockReconciliationRunList(IReadOnlyList<StockReconciliationRunResponse> StockReconciliationRuns);

public sealed record StockReconciliationReport(StockReconciliationRunResponse StockReconciliationRun, IReadOnlyList<StockDiscrepancyResponse> StockDiscrepancies);

/// <summary>
/// Pede uma conferência (<c>POST /stock/reconciliation-runs</c>). No Nest a varredura roda em segundo plano, em lotes de
/// 100 itens; aqui o saldo, o razão e os lotes de TODOS os itens vêm numa consulta agregada só, então a conferência
/// termina na própria requisição e já volta concluída (o contrato 202 + estado continua o mesmo).
/// </summary>
public sealed record RequestStockReconciliationCommand(Guid RequestedBy) : ICommand<StockReconciliationRunEnvelope>;

public sealed record ListStockReconciliationRunsQuery : IQuery<StockReconciliationRunList>;

public sealed record GetStockReconciliationReportQuery(Guid Id) : IQuery<StockReconciliationReport>;

internal sealed class StockReconciliationHandlers(
    IStockReconciliationRepository reconciliations, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<RequestStockReconciliationCommand, StockReconciliationRunEnvelope>,
      IQueryHandler<ListStockReconciliationRunsQuery, StockReconciliationRunList>,
      IQueryHandler<GetStockReconciliationReportQuery, StockReconciliationReport>
{
    /// <summary>Mesmos tetos do Nest: 20 conferências na lista, 100 diferenças no relatório.</summary>
    private const int RunsLimit = 20;
    private const int DiscrepanciesLimit = 100;

    public async Task<Result<StockReconciliationRunEnvelope>> Handle(RequestStockReconciliationCommand request, CancellationToken cancellationToken)
    {
        var run = StockReconciliationRun.Request(tenantContext.RequiredTenantId, ReconciliationTrigger.User, request.RequestedBy.ToString(), clock.GetUtcNow());
        var items = await reconciliations.SnapshotAsync(cancellationToken);
        reconciliations.Add(run);
        reconciliations.AddRange(run.Run(items, clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new StockReconciliationRunEnvelope(StockReconciliationRunResponse.From(run));
    }

    public async Task<Result<StockReconciliationRunList>> Handle(ListStockReconciliationRunsQuery request, CancellationToken cancellationToken) =>
        new StockReconciliationRunList([.. (await reconciliations.LatestAsync(RunsLimit, cancellationToken)).Select(StockReconciliationRunResponse.From)]);

    public async Task<Result<StockReconciliationReport>> Handle(GetStockReconciliationReportQuery request, CancellationToken cancellationToken)
    {
        var run = await reconciliations.GetAsync(request.Id, cancellationToken);
        if (run is null)
        {
            return StockReconciliationErrors.RunNotFound;
        }

        var discrepancies = await reconciliations.DiscrepanciesAsync(run.Id, DiscrepanciesLimit, cancellationToken);
        return new StockReconciliationReport(StockReconciliationRunResponse.From(run), [.. discrepancies.Select(StockDiscrepancyResponse.From)]);
    }
}
