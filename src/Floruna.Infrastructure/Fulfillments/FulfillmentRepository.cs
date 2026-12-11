using Floruna.Application.Abstractions;
using Floruna.Domain.Fulfillments;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Fulfillments;

internal sealed class FulfillmentRepository(FlorunaDbContext db, ITenantContext tenantContext) : IFulfillmentRepository
{
    public void Add(Fulfillment fulfillment) => db.Fulfillments.Add(fulfillment);

    public void Add(DeliveryTask task) => db.DeliveryTasks.Add(task);

    public void Add(StateTransition transition) => db.StateTransitions.Add(transition);

    public Task<Fulfillment?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

    public async Task<Fulfillment?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Trava de linha exige transação: use IUnitOfWork.ExecuteInTransactionAsync.");
        }

        var tenant = tenantContext.RequiredTenantId.Value;
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM fulfillments WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
        return await db.Fulfillments.FirstOrDefaultAsync(f => f.Id == id, cancellationToken);
    }

    public Task<Fulfillment?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(f => f.OrderId == orderId, cancellationToken);

    public Task<DeliveryTask?> GetOpenTaskAsync(Guid fulfillmentId, CancellationToken cancellationToken) =>
        db.DeliveryTasks.FirstOrDefaultAsync(t => t.FulfillmentId == fulfillmentId && t.State == DeliveryTaskStates.Open, cancellationToken);

    public Task<bool> TransitionRecordedAsync(Guid fulfillmentId, string idempotencyKey, CancellationToken cancellationToken)
    {
        var id = fulfillmentId.ToString();
        return db.StateTransitions.AnyAsync(t => t.AggregateType == "fulfillment" && t.AggregateId == id && t.IdempotencyKey == idempotencyKey, cancellationToken);
    }

    public async Task<IReadOnlyList<Fulfillment>> ListAsync(string? state, int limit, CancellationToken cancellationToken) =>
        await db.Fulfillments.AsNoTracking()
            .Where(f => state == null || f.State == state)
            .OrderBy(f => f.ScheduledFor != null).ThenBy(f => f.ScheduledFor).ThenByDescending(f => f.CreatedAt).ThenBy(f => f.Id)
            .Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DeliveryTask>> ListTasksAsync(Guid fulfillmentId, CancellationToken cancellationToken) =>
        await db.DeliveryTasks.AsNoTracking().Where(t => t.FulfillmentId == fulfillmentId).OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToListAsync(cancellationToken);
}
