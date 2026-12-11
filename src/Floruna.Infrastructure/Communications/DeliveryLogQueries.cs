using Floruna.Application.Communications;
using Floruna.Domain.Communications;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Communications;

internal sealed class DeliveryLogQueries(FlorunaDbContext db) : IDeliveryLogQueries
{
    public async Task<IReadOnlyList<Notification>> ListNotificationsAsync(string? state, Guid? orderId, int limit, CancellationToken cancellationToken) =>
        await db.Notifications.AsNoTracking()
            .Where(n => state == null || n.State == state)
            .Where(n => orderId == null || n.AggregateId == orderId)
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<WebhookDelivery>> ListWebhookDeliveriesAsync(string? state, string? eventType, int limit, CancellationToken cancellationToken) =>
        await db.WebhookDeliveries.AsNoTracking()
            .Where(w => state == null || w.State == state)
            .Where(w => eventType == null || w.EventType == eventType)
            .OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id)
            .Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DeliveryAttempt>> AttemptsOfAsync(string targetType, Guid targetId, int limit, CancellationToken cancellationToken) =>
        await db.DeliveryAttempts.AsNoTracking()
            .Where(a => a.TargetType == targetType && a.TargetId == targetId)
            .OrderBy(a => a.Attempt).Take(limit).ToListAsync(cancellationToken);
}
