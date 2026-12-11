using Floruna.Application.Metrics;
using Floruna.Domain.Inventory;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Metrics;

internal sealed class MetricsQueries(FlorunaDbContext db) : IMetricsQueries
{
    public async Task<IReadOnlyList<SalesRow>> SalesAsync(DateTimeOffset since, DateTimeOffset? before, CancellationToken cancellationToken)
    {
        var query = db.Orders.AsNoTracking()
            .Where(o => o.CreatedAt >= since && o.Status != Domain.Ordering.OrderStatus.Cancelado && o.PaymentStatus == "approved");
        if (before is { } limit)
        {
            query = query.Where(o => o.CreatedAt < limit);
        }

        var rows = await query.Select(o => new
        {
            o.CreatedAt,
            o.Origin,
            o.PaymentMethod,
            o.SubtotalCents,
            o.DiscountCents,
            o.RefundedAmountCents,
            o.TotalCents,
            o.Items,
        }).ToListAsync(cancellationToken);
        return [.. rows.Select(o => new SalesRow(o.CreatedAt, o.Origin, o.PaymentMethod, o.SubtotalCents, o.DiscountCents, o.RefundedAmountCents, o.TotalCents, [.. o.Items]))];
    }

    public async Task<IReadOnlyDictionary<string, int>> OrdersByStatusAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Orders.AsNoTracking().GroupBy(o => o.Status).Select(g => new { Status = g.Key, N = g.Count() }).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => Domain.Ordering.OrderStatusContract.ToContract(r.Status), r => r.N, StringComparer.Ordinal);
    }

    public async Task<MovementsSummary> MovementsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var rows = await db.StockMovements.AsNoTracking().Where(m => m.CreatedAt >= since)
            .GroupBy(m => m.Type).Select(g => new { Type = g.Key, Units = g.Sum(m => (long)Math.Abs(m.Delta)) })
            .ToListAsync(cancellationToken);
        long Units(StockMovementType type) => rows.Where(r => r.Type == type).Sum(r => r.Units);
        return new MovementsSummary(Units(StockMovementType.Entrada), Units(StockMovementType.Venda), Units(StockMovementType.Perda), Units(StockMovementType.Ajuste));
    }

    public async Task<InventorySummary> InventoryAsync(CancellationToken cancellationToken)
    {
        var products = await db.Products.AsNoTracking()
            .Select(p => new { p.Id, p.CostCents, p.PriceCents, p.DiscountPriceCents, p.LowStockThreshold })
            .ToListAsync(cancellationToken);
        var onHand = await db.StockItems.AsNoTracking().Select(s => new { s.Id, s.OnHand }).ToDictionaryAsync(s => s.Id, s => s.OnHand, cancellationToken);
        long units = 0, cost = 0, retail = 0, low = 0, out_ = 0;
        foreach (var p in products)
        {
            var stock = onHand.TryGetValue(p.Id, out var v) ? v : 0;
            units += stock;
            cost += stock * (p.CostCents ?? 0);
            retail += stock * (p.DiscountPriceCents ?? p.PriceCents);
            low += stock <= p.LowStockThreshold ? 1 : 0;
            out_ += stock == 0 ? 1 : 0;
        }

        return new InventorySummary(products.Count, units, cost, retail, low, out_);
    }

    public async Task<ExpiringSummary> ExpiringUntilAsync(DateTimeOffset horizon, CancellationToken cancellationToken)
    {
        var row = await db.StockLots.AsNoTracking().Where(l => l.Remaining > 0 && l.ExpiresAt != null && l.ExpiresAt <= horizon)
            .GroupBy(_ => 1).Select(g => new { Lots = g.Count(), Units = g.Sum(l => (long)l.Remaining) }).FirstOrDefaultAsync(cancellationToken);
        return row is null ? new ExpiringSummary(0, 0) : new ExpiringSummary(row.Lots, row.Units);
    }

    public async Task<IReadOnlyDictionary<string, long>> FunnelCountsAsync(string sinceDate, CancellationToken cancellationToken)
    {
        var rows = await db.FunnelDaily.AsNoTracking().Where(f => string.Compare(f.Date, sinceDate) >= 0)
            .GroupBy(f => f.Event).Select(g => new { Event = g.Key, Count = g.Sum(f => (long)f.Count) }).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Event, r => r.Count, StringComparer.Ordinal);
    }

    public async Task<(long Orders, long Gmv)> PlacedOrdersAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var row = await db.Orders.AsNoTracking().Where(o => o.CreatedAt >= since && o.Status != Domain.Ordering.OrderStatus.Cancelado)
            .GroupBy(_ => 1).Select(g => new { Orders = g.LongCount(), Gmv = g.Sum(o => o.TotalCents) }).FirstOrDefaultAsync(cancellationToken);
        return row is null ? (0, 0) : (row.Orders, row.Gmv);
    }

    public async Task IncrementFunnelAsync(string date, string evt, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO funnel_daily (tenant_id, date, event, count) VALUES ({db.CurrentTenantId.Value}, {date}, {evt}, 1)
            ON CONFLICT (tenant_id, date, event) DO UPDATE SET count = funnel_daily.count + 1
            """, cancellationToken);
}
