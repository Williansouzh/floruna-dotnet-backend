using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Fiscal;

/// <summary>
/// Confere o crédito da plataforma no notas.dev e avisa antes de acabar: sem crédito, a emissão de TODAS as lojas para. O aviso vai para
/// os logs do painel da plataforma, que guardam avisos e erros.
/// </summary>
internal sealed partial class FiscalCreditsJob(
    IServiceScopeFactory scopes, TimeProvider clock, IOptions<BackgroundJobsOptions> jobs, IOptions<FiscalProviderOptions> options, ILogger<FiscalCreditsJob> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>Abaixo disto o aviso começa (a R$ 0,10 por nota, R$ 10).</summary>
    public const int LowCredits = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!jobs.Value.Enabled || string.IsNullOrWhiteSpace(options.Value.ProviderToken)
            || !string.Equals(options.Value.Provider, NotasDevFiscalProvider.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await CheckAsync(scope.ServiceProvider.GetRequiredService<NotasDevFiscalProvider>(), stoppingToken);
            }
#pragma warning disable CA1031 // um ciclo com erro não pode matar o job
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Uma conferência. Separada do laço para os testes chamarem sem esperar o timer.</summary>
    public async Task CheckAsync(NotasDevFiscalProvider provider, CancellationToken cancellationToken)
    {
        switch (await provider.CreditsAsync(cancellationToken))
        {
            case null:
                LogUnknown(logger);
                break;
            case 0:
                LogEmpty(logger);
                break;
            case < LowCredits and var notes:
                LogLow(logger, notes);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "O crédito do notas.dev acabou: nenhuma loja emite nota até recarregar.")]
    private static partial void LogEmpty(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "O crédito do notas.dev paga só mais {Notes} nota(s). Recarregue antes de acabar.")]
    private static partial void LogLow(ILogger logger, int notes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Não foi possível consultar o crédito do notas.dev.")]
    private static partial void LogUnknown(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Falha ao conferir o crédito do notas.dev")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
