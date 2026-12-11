using Floruna.Application.Abstractions;
using Floruna.Application.Production;
using Floruna.Domain.Inventory;
using Floruna.Domain.Production;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Production;

internal sealed class ProductionRepository(FlorunaDbContext db, ITenantContext tenantContext) : IProductionRepository
{
    public void Add(AssemblyJob job) => db.AssemblyJobs.Add(job);

    public void Add(MaterialAllocation allocation) => db.MaterialAllocations.Add(allocation);

    public void Add(MaterialConsumption consumption) => db.MaterialConsumptions.Add(consumption);

    public void Add(WasteRecord waste) => db.WasteRecords.Add(waste);

    public Task<AssemblyJob?> GetJobAsync(Guid id, CancellationToken cancellationToken) =>
        db.AssemblyJobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

    public async Task<AssemblyJob?> GetJobForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        await LockJobAsync(id, cancellationToken);
        return await db.AssemblyJobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken);
    }

    public Task<AssemblyJob?> GetJobByOrderItemAsync(Guid orderId, int orderItemIndex, CancellationToken cancellationToken) =>
        db.AssemblyJobs.AsNoTracking().FirstOrDefaultAsync(j => j.OrderId == orderId && j.OrderItemIndex == orderItemIndex, cancellationToken);

    public async Task<IReadOnlyList<MaterialAllocation>> GetAllocationsAsync(Guid jobId, CancellationToken cancellationToken) =>
        await db.MaterialAllocations.Where(a => a.JobId == jobId).OrderBy(a => a.CreatedAt).ThenBy(a => a.IdempotencyKey).ToListAsync(cancellationToken);

    public Task<WasteRecord?> GetWasteByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        db.WasteRecords.AsNoTracking().FirstOrDefaultAsync(w => w.IdempotencyKey == idempotencyKey, cancellationToken);

    public async Task<int> LockItemAndGetAvailableAsync(Guid inventoryItemId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await LockItemAsync(inventoryItemId, cancellationToken);
        var onHand = await db.InventoryLots
            .Where(l => l.InventoryItemId == inventoryItemId && l.Remaining > 0 && (l.ExpiresAt == null || l.ExpiresAt > now))
            .SumAsync(l => l.Remaining, cancellationToken);
        var held = await db.MaterialAllocations
            .Where(a => a.InventoryItemId == inventoryItemId && a.State == AllocationStates.Held)
            .SumAsync(a => a.ReservedQuantity, cancellationToken);
        return Math.Max(0, onHand - held);
    }

    public async Task<IReadOnlyList<InventoryLot>> GetLotsForWithdrawalAsync(Guid inventoryItemId, CancellationToken cancellationToken)
    {
        await LockItemAsync(inventoryItemId, cancellationToken);
        return await db.InventoryLots.Where(l => l.InventoryItemId == inventoryItemId && l.Remaining > 0).ToListAsync(cancellationToken);
    }

    private Task LockJobAsync(Guid id, CancellationToken cancellationToken)
    {
        EnsureTransaction();
        var tenant = tenantContext.RequiredTenantId.Value;
        return db.Database.ExecuteSqlAsync($"SELECT 1 FROM assembly_jobs WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
    }

    private Task LockItemAsync(Guid id, CancellationToken cancellationToken)
    {
        EnsureTransaction();
        var tenant = tenantContext.RequiredTenantId.Value;
        return db.Database.ExecuteSqlAsync($"SELECT 1 FROM inventory_items WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
    }

    private void EnsureTransaction()
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Trava de linha exige transação: use IUnitOfWork.ExecuteInTransactionAsync.");
        }
    }
}

internal sealed class ProductionQueries(FlorunaDbContext db) : IProductionQueries
{
    private const int ListLimit = 200;

    public async Task<IReadOnlyList<AssemblyJobResponse>> ListJobsAsync(string? state, string? dueDate, CancellationToken cancellationToken)
    {
        var jobs = await db.AssemblyJobs.AsNoTracking()
            .Where(j => state == null || j.State == state)
            .Where(j => dueDate == null || j.DueDate == dueDate)
            .OrderBy(j => j.DueDate != null).ThenBy(j => j.DueDate).ThenBy(j => j.CreatedAt)
            .Take(ListLimit).ToListAsync(cancellationToken);
        return [.. jobs.Select(AssemblyJobResponse.From)];
    }

    public async Task<IReadOnlyList<MaterialAllocationResponse>> AllocationsAsync(Guid jobId, CancellationToken cancellationToken) =>
        [.. (await db.MaterialAllocations.AsNoTracking().Where(a => a.JobId == jobId).OrderBy(a => a.CreatedAt).ThenBy(a => a.IdempotencyKey).ToListAsync(cancellationToken))
            .Select(MaterialAllocationResponse.From)];

    public async Task<IReadOnlyList<MaterialConsumptionResponse>> ConsumptionsAsync(Guid jobId, CancellationToken cancellationToken) =>
        [.. (await db.MaterialConsumptions.AsNoTracking().Where(c => c.JobId == jobId).OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken))
            .Select(MaterialConsumptionResponse.From)];

    public async Task<IReadOnlyList<WasteRecordResponse>> WasteAsync(Guid jobId, CancellationToken cancellationToken) =>
        [.. (await db.WasteRecords.AsNoTracking().Where(w => w.JobId == jobId).OrderBy(w => w.CreatedAt).ToListAsync(cancellationToken))
            .Select(WasteRecordResponse.From)];
}
