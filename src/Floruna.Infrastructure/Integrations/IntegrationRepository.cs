using Floruna.Application.Integrations;
using Floruna.Domain.Integrations;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Integrations;

internal sealed class IntegrationRepository(FlorunaDbContext db) : IIntegrationRepository
{
    public Task<IntegrationConfig?> GetAsync(CancellationToken cancellationToken) => db.IntegrationConfigs.FirstOrDefaultAsync(cancellationToken);

    public void Add(IntegrationConfig config) => db.IntegrationConfigs.Add(config);

    public Task<WebhookSubscription?> FindSubscriptionAsync(string url, CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.FirstOrDefaultAsync(s => s.Url == url, cancellationToken);

    public void Add(WebhookSubscription subscription) => db.WebhookSubscriptions.Add(subscription);
}
