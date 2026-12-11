using Floruna.Application.Abstractions;
using Floruna.Application.Integrations;
using Floruna.Application.Messaging;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Floruna.Infrastructure.Integrations;

/// <summary>
/// Entrega os webhooks devidos de todas as lojas: novos (criados pelo evento) e falhas cujo backoff venceu. Uma entrega
/// por escopo, para a falha de um parceiro não contaminar o DbContext do próximo.
/// </summary>
internal sealed partial class WebhookDispatchJob(
    IServiceScopeFactory scopes, TimeProvider clock, Microsoft.Extensions.Options.IOptions<BackgroundJobsOptions> options, ILogger<WebhookDispatchJob> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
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

    /// <summary>Um ciclo. Público para os testes chamarem sem esperar o timer. Devolve quantas foram entregues.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<(Guid TenantId, Guid DeliveryId)> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<IWebhookDeliveryRepository>().DueAsync(clock.GetUtcNow(), BatchSize, cancellationToken);
        }

        var delivered = 0;
        foreach (var (tenantId, deliveryId) in due)
        {
            await using var scope = scopes.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var tenant = await provider.GetRequiredService<ITenantRepository>().GetByIdAsync(new TenantId(tenantId), cancellationToken);
            if (tenant is null)
            {
                continue;
            }

            provider.GetRequiredService<TenantContext>()
                .Set(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(clock.GetUtcNow())));
            var result = await provider.GetRequiredService<ISender>().Send(new DeliverWebhookCommand(deliveryId), cancellationToken);
            if (result is { IsSuccess: true, Value: true })
            {
                delivered++;
            }
            else
            {
                LogNotDelivered(logger, deliveryId, tenant.Slug.Value);
            }
        }

        return delivered;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {DeliveryId} da loja {Slug} não foi entregue nesta tentativa")]
    private static partial void LogNotDelivered(ILogger logger, Guid deliveryId, string slug);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha no ciclo de entrega de webhooks")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}
