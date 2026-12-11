using Floruna.Application.Abstractions;
using Floruna.Application.Finance;
using Floruna.Domain.Finance;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Finance;

internal sealed class FinanceRepository(FlorunaDbContext db, ITenantContext tenantContext) : IFinanceRepository
{
    public void Add(Supplier supplier) => db.Suppliers.Add(supplier);

    public void Add(FinancialEntry entry) => db.FinancialEntries.Add(entry);

    public void Add(FinancialSettlement settlement) => db.FinancialSettlements.Add(settlement);

    public void Add(PurchaseOrder purchase) => db.PurchaseOrders.Add(purchase);

    public void Add(GoodsReceipt receipt) => db.GoodsReceipts.Add(receipt);

    public async Task EnsureDefaultsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenant = tenantContext.RequiredTenantId.Value;
        // INSERT ... ON CONFLICT: duas primeiras leituras simultâneas não criam o plano de contas em dobro.
        foreach (var (direction, name, key) in FinanceDefaults.Categories)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO financial_categories (id, tenant_id, direction, name, color, active, system_key, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {tenant}, {direction}, {name}, '#7a2e3d', TRUE, {key}, {now}, {now})
                ON CONFLICT (tenant_id, system_key) WHERE system_key <> '' DO NOTHING
                """, cancellationToken);
        }

        foreach (var (name, type, key) in FinanceDefaults.Accounts)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO cash_accounts (id, tenant_id, name, type, opening_balance, active, include_in_projection, system_key, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {tenant}, {name}, {type}, 0, TRUE, TRUE, {key}, {now}, {now})
                ON CONFLICT (tenant_id, system_key) WHERE system_key <> '' DO NOTHING
                """, cancellationToken);
        }
    }

    public async Task MarkOverdueAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.FinancialEntries
            .Where(e => (e.Status == FinancialEntryStatus.Scheduled || e.Status == FinancialEntryStatus.Partial) && e.DueDate < now && e.OpenAmount > 0)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, FinancialEntryStatus.Overdue), cancellationToken);

    public Task<Supplier?> GetSupplierAsync(Guid id, CancellationToken cancellationToken) =>
        db.Suppliers.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<FinancialEntry?> GetEntryForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        EnsureTransaction();
        var tenant = tenantContext.RequiredTenantId.Value;
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM financial_entries WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
        return await db.FinancialEntries.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
    }

    public Task<FinancialEntry?> FindEntryBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken) =>
        db.FinancialEntries.FirstOrDefaultAsync(e => e.OriginSourceKey == sourceKey, cancellationToken);

    public Task<FinancialSettlement?> GetSettlementAsync(Guid id, CancellationToken cancellationToken) =>
        db.FinancialSettlements.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<FinancialSettlement?> FindSettlementBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken) =>
        db.FinancialSettlements.AsNoTracking().FirstOrDefaultAsync(s => s.SourceKey == sourceKey, cancellationToken);

    public Task<bool> CashAccountExistsAsync(Guid id, CancellationToken cancellationToken) =>
        db.CashAccounts.AnyAsync(a => a.Id == id && a.Active, cancellationToken);

    public Task<bool> CategoryExistsAsync(Guid id, CancellationToken cancellationToken) =>
        db.FinancialCategories.AnyAsync(c => c.Id == id, cancellationToken);

    public async Task<Guid?> CategoryIdBySystemKeyAsync(string systemKey, CancellationToken cancellationToken) =>
        await db.FinancialCategories.Where(c => c.SystemKey == systemKey).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken);

    public async Task<PurchaseOrder?> GetPurchaseForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        EnsureTransaction();
        var tenant = tenantContext.RequiredTenantId.Value;
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM purchase_orders WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
        return await db.PurchaseOrders.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
    }

    public Task<GoodsReceipt?> FindReceiptByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        db.GoodsReceipts.AsNoTracking().FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, cancellationToken);

    public async Task<IReadOnlyList<GoodsReceipt>> ReceiptsOfAsync(Guid purchaseOrderId, CancellationToken cancellationToken) =>
        await db.GoodsReceipts.AsNoTracking().Where(r => r.PurchaseOrderId == purchaseOrderId).ToListAsync(cancellationToken);

    private void EnsureTransaction()
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Trava de linha exige transação: use IUnitOfWork.ExecuteInTransactionAsync.");
        }
    }
}

internal sealed class FinanceQueries(FlorunaDbContext db) : IFinanceQueries
{
    public async Task<IReadOnlyList<SupplierResponse>> SuppliersAsync(CancellationToken cancellationToken) =>
        [.. (await db.Suppliers.AsNoTracking().OrderByDescending(s => s.Active).ThenBy(s => s.Name).ToListAsync(cancellationToken)).Select(SupplierResponse.From)];

    public async Task<FinanceConfiguration> ConfigurationAsync(CancellationToken cancellationToken)
    {
        var categories = await db.FinancialCategories.AsNoTracking().Where(c => c.Active).OrderBy(c => c.Direction).ThenBy(c => c.Name).ToListAsync(cancellationToken);
        var accounts = await db.CashAccounts.AsNoTracking().Where(a => a.Active).OrderBy(a => a.Type).ThenBy(a => a.Name).ToListAsync(cancellationToken);
        return new FinanceConfiguration([.. categories.Select(FinancialCategoryResponse.From)], [.. accounts.Select(CashAccountResponse.From)]);
    }

    public async Task<IReadOnlyList<FinancialEntryResponse>> EntriesAsync(string? direction, string? status, CancellationToken cancellationToken)
    {
        var query = db.FinancialEntries.AsNoTracking();
        if (direction is not null)
        {
            query = query.Where(e => e.Direction == direction);
        }

        if (status is not null)
        {
            query = query.Where(e => e.Status == status);
        }

        var rows = await query.OrderBy(e => e.DueDate).ThenByDescending(e => e.CreatedAt).Take(500).ToListAsync(cancellationToken);
        return [.. rows.Select(FinancialEntryResponse.From)];
    }

    public async Task<IReadOnlyList<DashboardSummaryRow>> OpenSummaryAsync(CancellationToken cancellationToken)
    {
        var rows = await db.FinancialEntries.AsNoTracking()
            .Where(e => e.Status != FinancialEntryStatus.Canceled && e.Status != FinancialEntryStatus.Settled)
            .GroupBy(e => new { e.Direction, e.Status })
            .Select(g => new { g.Key.Direction, g.Key.Status, Amount = g.Sum(e => e.OpenAmount), Count = g.LongCount() })
            .ToListAsync(cancellationToken);
        return [.. rows.OrderBy(r => r.Direction, StringComparer.Ordinal).ThenBy(r => r.Status, StringComparer.Ordinal)
            .Select(r => new DashboardSummaryRow(new DirectionStatusKey(r.Direction, r.Status), r.Amount, r.Count))];
    }

    public async Task<IReadOnlyList<DirectionAmountRow>> RealizedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        // Baixas do período por direção do título; estorno conta negativo.
        var rows = await db.FinancialSettlements.AsNoTracking()
            .Where(s => s.OccurredAt >= since)
            .Join(db.FinancialEntries.AsNoTracking(), s => s.EntryId, e => e.Id, (s, e) => new { e.Direction, Amount = s.Type == FinancialSettlementType.Reversal ? -s.Amount : s.Amount })
            .GroupBy(x => x.Direction)
            .Select(g => new { Direction = g.Key, Amount = g.Sum(x => x.Amount) })
            .ToListAsync(cancellationToken);
        return [.. rows.OrderBy(r => r.Direction, StringComparer.Ordinal).Select(r => new DirectionAmountRow(r.Direction, r.Amount))];
    }

    public async Task<IReadOnlyList<DirectionAmountRow>> ProjectedUntilAsync(DateTimeOffset until, CancellationToken cancellationToken)
    {
        var rows = await db.FinancialEntries.AsNoTracking()
            .Where(e => (e.Status == FinancialEntryStatus.Scheduled || e.Status == FinancialEntryStatus.Partial || e.Status == FinancialEntryStatus.Overdue) && e.DueDate <= until)
            .GroupBy(e => e.Direction)
            .Select(g => new { Direction = g.Key, Amount = g.Sum(e => e.OpenAmount) })
            .ToListAsync(cancellationToken);
        return [.. rows.OrderBy(r => r.Direction, StringComparer.Ordinal).Select(r => new DirectionAmountRow(r.Direction, r.Amount))];
    }

    public async Task<IReadOnlyList<CashFlowRow>> CashFlowAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var rows = await db.FinancialEntries.AsNoTracking()
            .Where(e => e.Status != FinancialEntryStatus.Canceled && e.DueDate >= from && e.DueDate <= to)
            .Select(e => new { e.DueDate, e.Direction, e.OpenAmount })
            .ToListAsync(cancellationToken);
        // Dia em UTC, como o $dateToString do Nest (vencimentos chegam como data pura = meia-noite UTC).
        return [.. rows
            .GroupBy(r => (Date: r.DueDate.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), r.Direction))
            .OrderBy(g => g.Key.Date, StringComparer.Ordinal).ThenBy(g => g.Key.Direction, StringComparer.Ordinal)
            .Select(g => new CashFlowRow(new CashFlowKey(g.Key.Date, g.Key.Direction), g.Sum(r => r.OpenAmount)))];
    }

    public async Task<IReadOnlyList<PurchaseOrderResponse>> PurchasesAsync(CancellationToken cancellationToken) =>
        [.. (await db.PurchaseOrders.AsNoTracking().OrderByDescending(p => p.CreatedAt).Take(300).ToListAsync(cancellationToken)).Select(PurchaseOrderResponse.From)];

    public async Task<PurchaseOrderResponse?> PurchaseAsync(Guid id, CancellationToken cancellationToken) =>
        await db.PurchaseOrders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken) is { } purchase ? PurchaseOrderResponse.From(purchase) : null;

    public async Task<IReadOnlyList<PurchaseSuggestion>> SuggestionsAsync(CancellationToken cancellationToken)
    {
        // Calculado na hora (o valor está no cálculo, não numa cópia): limite de alerta + 7 dias de cobertura − saldo.
        const int coverageDays = 7;
        var rows = await db.Products.AsNoTracking()
            .GroupJoin(db.StockItems.AsNoTracking(), p => p.Id, s => s.Id, (p, stock) => new { p, stock })
            .SelectMany(x => x.stock.DefaultIfEmpty(), (x, s) => new { x.p.Id, x.p.Name, x.p.LowStockThreshold, x.p.CostCents, Stock = s == null ? 0 : s.OnHand })
            .Where(x => x.Stock <= x.LowStockThreshold)
            .OrderBy(x => x.Stock).ThenBy(x => x.Name)
            .Take(200)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new PurchaseSuggestion(
            r.Id.Value.ToString(), r.Name, r.Stock, r.LowStockThreshold, Math.Max(r.LowStockThreshold + coverageDays - r.Stock, 1), r.CostCents ?? 0))];
    }

    public async Task<IReadOnlyList<GoodsReceiptResponse>> ReceiptsAsync(Guid purchaseOrderId, CancellationToken cancellationToken) =>
        [.. (await db.GoodsReceipts.AsNoTracking().Where(r => r.PurchaseOrderId == purchaseOrderId).OrderBy(r => r.ReceivedAt).Take(200).ToListAsync(cancellationToken))
            .Select(GoodsReceiptResponse.From)];
}
