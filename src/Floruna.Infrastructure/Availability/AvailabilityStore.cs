using Floruna.Application.Availability;
using Floruna.Domain.Availability;
using Floruna.Domain.Production;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Availability;

internal sealed class AvailabilityStore(FlorunaDbContext db) : IAvailabilityStore
{
    public void Add(AvailabilityQuote quote) => db.AvailabilityQuotes.Add(quote);

    public async Task<IReadOnlyList<MaterialSupply>> SupplyAsync(IReadOnlyCollection<Guid> inventoryItemIds, DateTimeOffset targetEnd, CancellationToken cancellationToken)
    {
        var lots = await db.InventoryLots.AsNoTracking()
            .Where(l => inventoryItemIds.Contains(l.InventoryItemId) && l.Remaining > 0)
            .GroupBy(l => l.InventoryItemId)
            .Select(g => new
            {
                Item = g.Key,
                OnHand = g.Sum(l => l.Remaining),
                Usable = g.Where(l => l.ExpiresAt == null || l.ExpiresAt >= targetEnd).Sum(l => l.Remaining),
            })
            .ToDictionaryAsync(r => r.Item, cancellationToken);
        var held = await db.MaterialAllocations.AsNoTracking()
            .Where(a => inventoryItemIds.Contains(a.InventoryItemId) && a.State == AllocationStates.Held)
            .GroupBy(a => a.InventoryItemId)
            .Select(g => new { Item = g.Key, Held = g.Sum(a => a.ReservedQuantity) })
            .ToDictionaryAsync(r => r.Item, r => r.Held, cancellationToken);

        return [.. inventoryItemIds.Select(id =>
        {
            lots.TryGetValue(id, out var row);
            held.TryGetValue(id, out var reserved);
            return new MaterialSupply(id, Math.Max(0, (row?.OnHand ?? 0) - reserved), row?.Usable ?? 0);
        })];
    }
}
