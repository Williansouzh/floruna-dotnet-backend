using Floruna.Application.Integrations;
using Floruna.Domain.Communications;
using Floruna.Domain.Integrations;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Integrations;

internal sealed class WebhookDeliveryStore(FlorunaDbContext db) : IWebhookDeliveryStore
{
    private const int MaxSubscriptions = 20;

    public async Task<IReadOnlyList<WebhookSubscription>> ActiveSubscriptionsAsync(CancellationToken cancellationToken) =>
        await db.WebhookSubscriptions.AsNoTracking().Where(s => s.Active).OrderBy(s => s.CreatedAt).Take(MaxSubscriptions).ToListAsync(cancellationToken);

    public Task<WebhookSubscription?> GetSubscriptionAsync(Guid id, CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<bool> DeliveryExistsAsync(Guid subscriptionId, string eventId, CancellationToken cancellationToken) =>
        db.WebhookDeliveries.AnyAsync(w => w.SubscriptionId == subscriptionId && w.EventId == eventId, cancellationToken);

    public void Add(WebhookDelivery delivery) => db.WebhookDeliveries.Add(delivery);

    public void Add(DeliveryAttempt attempt) => db.DeliveryAttempts.Add(attempt);

    public async Task<WebhookDelivery?> ClaimAsync(Guid id, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken)
    {
        var leaseUntil = now + lease;
        var claimed = await db.WebhookDeliveries
            .Where(w => w.Id == id && (w.State == DeliveryStates.Pending || w.State == DeliveryStates.Failed) && w.NextAttemptAt <= now && (w.LeaseUntil == null || w.LeaseUntil <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Attempts, w => w.Attempts + 1).SetProperty(w => w.LeaseUntil, leaseUntil), cancellationToken);
        if (claimed == 0)
        {
            return null;
        }

        // A linha pode já estar rastreada (acabou de ser criada): o UPDATE passou por fora, então recarrega.
        var delivery = await db.WebhookDeliveries.FirstAsync(w => w.Id == id, cancellationToken);
        await db.Entry(delivery).ReloadAsync(cancellationToken);
        return delivery;
    }

    /// <summary>Consulta de PLATAFORMA (job): entregas vencidas de todas as lojas.</summary>
    public async Task<IReadOnlyList<(TenantId TenantId, Guid DeliveryId)>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        var rows = await db.WebhookDeliveries.IgnoreQueryFilters().AsNoTracking()
            .Where(w => (w.State == DeliveryStates.Pending || w.State == DeliveryStates.Failed) && w.NextAttemptAt <= now && (w.LeaseUntil == null || w.LeaseUntil <= now))
            .OrderBy(w => w.NextAttemptAt)
            .Take(limit)
            .Select(w => new { w.TenantId, w.Id })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => (r.TenantId, r.Id))];
    }
}
