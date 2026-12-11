using Floruna.Application.Commercial;
using Floruna.Domain.Commercial;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Commercial;

internal sealed class CommercialRepository(FlorunaDbContext db) : ICommercialRepository
{
    public void Add(FlowerSubscriptionPlan plan) => db.SubscriptionPlans.Add(plan);

    public void Add(FlowerSubscription subscription) => db.FlowerSubscriptions.Add(subscription);

    public void Add(EventProposal proposal) => db.EventProposals.Add(proposal);

    public Task<FlowerSubscriptionPlan?> GetPlanAsync(Guid id, CancellationToken cancellationToken) =>
        db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<FlowerSubscription?> GetSubscriptionAsync(Guid id, CancellationToken cancellationToken) =>
        db.FlowerSubscriptions.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<EventProposal?> GetProposalAsync(Guid id, CancellationToken cancellationToken) =>
        db.EventProposals.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public async Task<IReadOnlyList<FlowerSubscriptionPlan>> PlansAsync(bool activeOnly, CancellationToken cancellationToken) =>
        await db.SubscriptionPlans.AsNoTracking().Where(p => !activeOnly || p.Active).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<FlowerSubscription>> SubscriptionsAsync(string? status, int limit, CancellationToken cancellationToken) =>
        await db.FlowerSubscriptions.AsNoTracking().Where(s => status == null || s.Status == status)
            .OrderByDescending(s => s.CreatedAt).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<EventProposal>> ProposalsAsync(int limit, CancellationToken cancellationToken) =>
        await db.EventProposals.AsNoTracking().OrderBy(p => p.EventDate).Take(limit).ToListAsync(cancellationToken);

    public async Task<long> CanceledSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        await db.FlowerSubscriptions.LongCountAsync(s => s.Status == FlowerSubscriptionStatus.Canceled && s.CanceledAt >= since, cancellationToken);
}
