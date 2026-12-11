using Floruna.Application.Inventory;
using Floruna.Domain.Catalog;
using Floruna.Domain.Inventory;
using Floruna.Domain.Production;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Inventory;

internal sealed class InventoryItemRepository(FlorunaDbContext db) : IInventoryItemRepository
{
    public void Add(InventoryItem item) => db.InventoryItems.Add(item);

    public void Add(VariantInventoryLink link) => db.VariantInventoryLinks.Add(link);

    public Task<InventoryItem?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

    public Task<InventoryItem?> GetTrackedAsync(Guid id, CancellationToken cancellationToken) =>
        db.InventoryItems.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

    public Task<bool> CodeExistsAsync(string code, Guid? excludeId, CancellationToken cancellationToken) =>
        db.InventoryItems.AnyAsync(i => i.Code == code && (excludeId == null || i.Id != excludeId), cancellationToken);

    public Task<int> CountActiveLinksAsync(Guid inventoryItemId, CancellationToken cancellationToken) =>
        db.VariantInventoryLinks.CountAsync(l => l.InventoryItemId == inventoryItemId && l.IsActive, cancellationToken);

    public Task<VariantInventoryLink?> GetLinkAsync(string variantId, CancellationToken cancellationToken) =>
        db.VariantInventoryLinks.AsNoTracking().FirstOrDefaultAsync(l => l.VariantId == variantId, cancellationToken);

    public Task<VariantInventoryLink?> GetTrackedLinkAsync(string variantId, CancellationToken cancellationToken) =>
        db.VariantInventoryLinks.FirstOrDefaultAsync(l => l.VariantId == variantId, cancellationToken);

    public async Task<Guid?> FindProductOfVariantAsync(string variantId, CancellationToken cancellationToken)
    {
        var id = new VariantId(variantId);
        var product = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Variants.Any(v => v.Id == id), cancellationToken);
        return product?.Id.Value;
    }

    public async Task<InventoryItemBalance> BalanceAsync(Guid inventoryItemId, CancellationToken cancellationToken)
    {
        var lots = await db.InventoryLots.AsNoTracking().Where(l => l.InventoryItemId == inventoryItemId)
            .GroupBy(l => 1)
            .Select(g => new { OnHand = g.Sum(l => l.Remaining), Last = g.Max(l => (DateTimeOffset?)l.ReceivedAt) })
            .FirstOrDefaultAsync(cancellationToken);
        var held = await db.MaterialAllocations.AsNoTracking()
            .Where(a => a.InventoryItemId == inventoryItemId && a.State == AllocationStates.Held)
            .SumAsync(a => (int?)a.ReservedQuantity, cancellationToken) ?? 0;
        return new InventoryItemBalance(lots?.OnHand ?? 0, held, lots?.Last);
    }

    public async Task<(IReadOnlyList<InventoryItem> Items, int Total)> ListAsync(
        string? search, string? type, string? unit, bool onlyActive, int page, int limit, CancellationToken cancellationToken)
    {
        var query = db.InventoryItems.AsNoTracking().AsQueryable();
        if (type is not null)
        {
            query = query.Where(i => i.Type == type);
        }

        if (unit is not null)
        {
            query = query.Where(i => i.Unit == unit);
        }

        if (onlyActive)
        {
            query = query.Where(i => i.IsActive);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = $"%{search.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
            query = query.Where(i => EF.Functions.ILike(i.Name, like) || EF.Functions.ILike(i.Code, like));
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(i => i.Name).ThenBy(i => i.Id).Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return (items, total);
    }
}

internal sealed class InventorySourceQueries(FlorunaDbContext db) : IInventorySourceQueries
{
    public async Task<LastCompletedRun?> LastCompletedRunAsync(CancellationToken cancellationToken)
    {
        var run = await db.Set<StockReconciliationRun>().AsNoTracking()
            .Where(r => r.State == ReconciliationRunState.Completed && r.FinishedAt != null)
            .OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id)
            .Select(r => new { r.FinishedAt, r.DiscrepanciesFound })
            .FirstOrDefaultAsync(cancellationToken);
        return run is null ? null : new LastCompletedRun(run.FinishedAt!.Value, run.DiscrepanciesFound);
    }

    public Task<int> CountProductsWithoutBalanceAsync(CancellationToken cancellationToken) =>
        db.Products.AsNoTracking().CountAsync(p => !db.StockItems.Any(s => s.Id == p.Id), cancellationToken);

    public async Task<IReadOnlyList<(Guid ProductId, int OnHand, int Reserved)>> AvailabilityAsync(
        IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken)
    {
        var ids = productIds.Select(id => new ProductId(id)).ToList();
        var rows = await db.StockItems.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.OnHand, s.Reserved }).ToListAsync(cancellationToken);
        return [.. rows.Select(r => (r.Id.Value, r.OnHand, r.Reserved))];
    }
}
