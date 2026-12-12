using Floruna.Application.Abstractions;
using Floruna.Application.Loyalty;
using Floruna.Application.Messaging;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Floruna.Infrastructure.Loyalty;

/// <summary>
/// Réguas de relacionamento (lembrete de pagamento, convite para avaliar, saldo a vencer, reativação e datas do CRM).
/// A cada 15 minutos passa por todas as lojas ativas, um escopo por loja: falha numa não para as outras. O que garante
/// "um e-mail por fato" são os marcadores gravados com trava de linha, não o horário do job.
/// </summary>
internal sealed partial class LoyaltyOutreachJob(IServiceScopeFactory scopes, TimeProvider clock, Microsoft.Extensions.Options.IOptions<BackgroundJobsOptions> options, ILogger<LoyaltyOutreachJob> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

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

    /// <summary>Um ciclo. Público para os testes chamarem sem esperar o timer.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> tenantIds;
        await using (var scope = scopes.CreateAsyncScope())
        {
            tenantIds = await scope.ServiceProvider.GetRequiredService<IOutreachQueries>().ActiveTenantIdsAsync(cancellationToken);
        }

        var queued = 0;
        foreach (var tenantId in tenantIds)
        {
            await using var scope = scopes.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var tenant = await provider.GetRequiredService<ITenantRepository>().GetByIdAsync(new TenantId(tenantId), cancellationToken);
            if (tenant is null)
            {
                continue;
            }

            provider.GetRequiredService<TenantContext>().Set(new ResolvedTenant(
                tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(clock.GetUtcNow()), tenant.TimeZone));
            try
            {
                var result = await provider.GetRequiredService<ISender>().Send(new RunOutreachCommand(), cancellationToken);
                if (result.IsSuccess && result.Value.Total > 0)
                {
                    queued += result.Value.Total;
                    LogQueued(logger, tenant.Slug.Value, result.Value.PaymentReminders, result.Value.ReviewInvites, result.Value.ExpiryWarnings, result.Value.WinBacks, result.Value.OccasionReminders);
                }
            }
#pragma warning disable CA1031 // uma loja com erro não para as outras
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogTenantFailed(logger, tenant.Slug.Value, ex);
            }
        }

        return queued;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Réguas da loja {Slug}: {Payment} lembrete(s) de pagamento, {Reviews} convite(s) para avaliar, {Expiring} aviso(s) de saldo, {WinBacks} reativação(ões), {Occasions} data(s)")]
    private static partial void LogQueued(ILogger logger, string slug, int payment, int reviews, int expiring, int winBacks, int occasions);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha nas réguas da loja {Slug}")]
    private static partial void LogTenantFailed(ILogger logger, string slug, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha no ciclo das réguas de relacionamento")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}
