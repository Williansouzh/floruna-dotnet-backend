using Floruna.Application.Loyalty;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Loyalty;

/// <summary>Consultas das réguas. Tudo na loja corrente (filtro de loja ativo); só a lista de lojas é da plataforma.</summary>
internal sealed class OutreachQueries(FlorunaDbContext db) : IOutreachQueries
{
    public async Task<IReadOnlyList<Guid>> ActiveTenantIdsAsync(CancellationToken cancellationToken) =>
        await db.Tenants.AsNoTracking().Where(t => t.Status == TenantStatus.Active).Select(t => t.Id.Value).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<OrderId>> PendingOrdersToRemindAsync(DateTimeOffset createdBefore, DateTimeOffset payableUntil, int limit, CancellationToken cancellationToken) =>
        await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Pendente && o.RecoveryEmailSentAt == null && o.CreatedAt <= createdBefore
                && o.PaymentDeadline > payableUntil && o.Customer.Email != null && o.PrivacyErasedAt == null)
            .OrderBy(o => o.CreatedAt).Take(limit).Select(o => o.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<OrderId>> DeliveredOrdersToInviteAsync(DateTimeOffset deliveredBefore, int limit, CancellationToken cancellationToken) =>
        await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Entregue && o.ReviewInviteSentAt == null && o.DeliveredAt != null && o.DeliveredAt <= deliveredBefore
                && o.Customer.Email != null && o.PrivacyErasedAt == null)
            .OrderBy(o => o.DeliveredAt).Take(limit).Select(o => o.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> AccountsWithCashbackExpiringAsync(DateTimeOffset now, DateTimeOffset until, int limit, CancellationToken cancellationToken) =>
        await db.LoyaltyEntries.AsNoTracking()
            .Where(e => e.Currency == LoyaltyCurrency.Cashback && e.Remaining > 0 && e.ExpiresAt > now && e.ExpiresAt <= until && e.ExpiryWarnedAt == null)
            .Select(e => e.AccountId).Distinct().Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> DormantAccountsAsync(DateTimeOffset inactiveSince, int limit, CancellationToken cancellationToken) =>
        await db.LoyaltyAccounts.AsNoTracking()
            .Where(a => a.OptInAt != null && a.OrdersCount > 0 && a.LastActivityAt != null && a.LastActivityAt <= inactiveSince
                && (a.WinBackSentAt == null || a.WinBackSentAt < a.LastActivityAt))
            .OrderBy(a => a.LastActivityAt).Take(limit).Select(a => a.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> RemindersDueAsync(DateTimeOffset now, DateTimeOffset until, int limit, CancellationToken cancellationToken) =>
        await db.CustomerReminders.AsNoTracking()
            .Where(r => r.Active && r.NextDate > now && r.NextDate <= until && (r.RemindedFor == null || r.RemindedFor != r.NextDate))
            .OrderBy(r => r.NextDate).Take(limit).Select(r => r.Id).ToListAsync(cancellationToken);

    /// <summary>UPDATE condicional: duas réplicas disputando a mesma data, só uma leva.</summary>
    public async Task<string?> ClaimReminderAsync(Guid reminderId, CancellationToken cancellationToken)
    {
        var claimed = await db.CustomerReminders
            .Where(r => r.Id == reminderId && (r.RemindedFor == null || r.RemindedFor != r.NextDate))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.RemindedFor, r => r.NextDate), cancellationToken);
        return claimed == 0 ? null
            : await db.CustomerReminders.AsNoTracking().Where(r => r.Id == reminderId).Select(r => r.CustomerEmail).FirstOrDefaultAsync(cancellationToken);
    }
}
