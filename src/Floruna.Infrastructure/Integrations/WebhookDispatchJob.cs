using Floruna.Application.Abstractions;
using Floruna.Application.Integrations;
using Floruna.Domain.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Integrations;

/// <summary>Reentrega as entregas de webhook vencidas (falhas com backoff e leases que expiraram). A primeira tentativa acontece na hora, no handler.</summary>
internal sealed partial class WebhookDispatchJob(IServiceScopeFactory scopes, TimeProvider clock, IOptions<BackgroundJobsOptions> options, ILogger<WebhookDispatchJob> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
#pragma warning disable CA1031 // um ciclo com erro não pode matar o job
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogCycleFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Um ciclo. Público para os testes chamarem sem esperar o timer. Devolve quantas entregas foram tentadas.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<(Floruna.SharedKernel.TenantId TenantId, Guid DeliveryId)> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<IWebhookDeliveryStore>().DueAsync(clock.GetUtcNow(), BatchSize, cancellationToken);
        }

        var attempted = 0;
        foreach (var (tenantId, deliveryId) in due)
        {
            // Um escopo por entrega: falha numa não contamina o DbContext da próxima.
            await using var scope = scopes.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var tenant = await provider.GetRequiredService<ITenantRepository>().GetByIdAsync(tenantId, cancellationToken);
            if (tenant is null)
            {
                continue;
            }

            provider.GetRequiredService<TenantContext>()
                .Set(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(clock.GetUtcNow()), tenant.TimeZone));
            await provider.GetRequiredService<IWebhookDispatcher>().AttemptAsync(deliveryId, cancellationToken);
            attempted++;
        }

        return attempted;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhooks: falha no ciclo de reentrega")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}
