using Floruna.Domain.Inventory;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Inventory;

internal sealed class StockReconciliationRepository(FlorunaDbContext db) : IStockReconciliationRepository
{
    public void Add(StockReconciliationRun run) => db.Set<StockReconciliationRun>().Add(run);

    public void AddRange(IEnumerable<StockDiscrepancy> discrepancies) => db.Set<StockDiscrepancy>().AddRange(discrepancies);

    public Task<StockReconciliationRun?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<StockReconciliationRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<StockReconciliationRun>> LatestAsync(int limit, CancellationToken cancellationToken) =>
        await db.Set<StockReconciliationRun>().AsNoTracking().OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<StockDiscrepancy>> DiscrepanciesAsync(Guid runId, int limit, CancellationToken cancellationToken) =>
        await db.Set<StockDiscrepancy>().AsNoTracking().Where(d => d.RunId == runId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(limit).ToListAsync(cancellationToken);

    /// <summary>Subconsultas correlacionadas: o filtro de loja vale em cada uma (o razão e os lotes de outra loja nunca entram).</summary>
    public async Task<IReadOnlyList<StockItemSnapshot>> SnapshotAsync(CancellationToken cancellationToken)
    {
        var rows = await db.StockItems.AsNoTracking()
            .OrderBy(i => i.Id)
            .Select(i => new
            {
                i.Id,
                i.OnHand,
                Ledger = db.StockMovements.Where(m => m.ProductId == i.Id).Sum(m => (int?)m.Delta) ?? 0,
                Received = db.StockLots.Where(l => l.ProductId == i.Id).Sum(l => (int?)l.InitialQuantity) ?? 0,
                Remaining = db.StockLots.Where(l => l.ProductId == i.Id).Sum(l => (int?)l.Remaining) ?? 0,
            })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new StockItemSnapshot(r.Id, r.OnHand, r.Ledger, r.Received, r.Remaining))];
    }
}
