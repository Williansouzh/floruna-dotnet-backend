using Floruna.Application.Analytics;
using Floruna.Domain.Inventory;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Metrics;

internal sealed class AnalyticsQueries(FlorunaDbContext db) : IAnalyticsQueries
{
    public async Task<IReadOnlyList<OrderFact>> OrdersAsync(DateTimeOffset from, CancellationToken cancellationToken) =>
        await db.Orders.AsNoTracking()
            .Where(o => o.CreatedAt >= from && o.Status != Domain.Ordering.OrderStatus.Cancelado)
            .Select(o => new OrderFact(o.CreatedAt, o.TotalCents))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<WasteFact>> WasteAsync(DateTimeOffset from, CancellationToken cancellationToken)
    {
        var rows = await db.StockMovements.AsNoTracking()
            .Where(m => m.CreatedAt >= from && m.Type == StockMovementType.Perda)
            .Select(m => new { m.CreatedAt, m.Delta, m.Lots })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(m => new WasteFact(m.CreatedAt, Math.Abs(m.Delta), m.Lots.Sum(l => l.Quantity * (l.UnitCostCents ?? 0))))];
    }
}
