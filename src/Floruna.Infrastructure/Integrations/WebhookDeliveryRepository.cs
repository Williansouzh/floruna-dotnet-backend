using Floruna.Application.Integrations;
using Floruna.Domain.Communications;
using Floruna.Domain.Integrations;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Integrations;

internal sealed class WebhookDeliveryRepository(FlorunaDbContext db) : IWebhookDeliveryRepository
{
    private static readonly string[] Retryable = [DeliveryStates.Pending, DeliveryStates.Failed];

    public async Task<IReadOnlyList<WebhookSubscription>> ActiveForAsync(string eventType, CancellationToken cancellationToken)
    {
        // A loja tem uma configuração (espelhada em poucas assinaturas): filtra o evento em memória, sem depender de como
        // o array de texto é traduzido.
        var active = await db.WebhookSubscriptions.Where(s => s.Active).Take(20).ToListAsync(cancellationToken);
        return [.. active.Where(s => s.Events.Contains(eventType))];
    }

    public Task<bool> ExistsAsync(Guid subscriptionId, string eventId, CancellationToken cancellationToken) =>
        db.WebhookDeliveries.AnyAsync(d => d.SubscriptionId == subscriptionId && d.EventId == eventId, cancellationToken);

    public void Add(WebhookDelivery delivery) => db.WebhookDeliveries.Add(delivery);

    public void Add(DeliveryAttempt attempt) => db.DeliveryAttempts.Add(attempt);

    public async Task<bool> TryClaimAsync(Guid deliveryId, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken)
    {
        var until = now + lease;
        var claimed = await db.WebhookDeliveries
            .Where(d => d.Id == deliveryId && Retryable.Contains(d.State) && d.NextAttemptAt <= now && (d.LeaseUntil == null || d.LeaseUntil < now))
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.LeaseUntil, until).SetProperty(d => d.Attempts, d => d.Attempts + 1), cancellationToken);
        return claimed == 1;
    }

    public Task<WebhookDelivery?> GetAsync(Guid deliveryId, CancellationToken cancellationToken) =>
        db.WebhookDeliveries.FirstOrDefaultAsync(d => d.Id == deliveryId, cancellationToken);

    public Task<WebhookSubscription?> GetSubscriptionAsync(Guid subscriptionId, CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);

    public async Task<IReadOnlyList<(Guid TenantId, Guid DeliveryId)>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        var rows = await db.WebhookDeliveries.IgnoreQueryFilters().AsNoTracking()
            .Where(d => Retryable.Contains(d.State) && d.NextAttemptAt <= now && (d.LeaseUntil == null || d.LeaseUntil < now))
            .OrderBy(d => d.NextAttemptAt).Take(limit)
            .Select(d => new { d.TenantId, d.Id }).ToListAsync(cancellationToken);
        return [.. rows.Select(r => (r.TenantId.Value, r.Id))];
    }
}
