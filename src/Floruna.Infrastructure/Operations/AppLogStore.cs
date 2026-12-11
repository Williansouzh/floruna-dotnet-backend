using System.Threading.Channels;
using Floruna.Application.Operations;
using Floruna.Domain.Operations;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Floruna.Infrastructure.Operations;

/// <summary>
/// Fila em memória entre o logger e o banco. Gravar a cada linha, na thread de quem logou, seria lento e frágil: aqui
/// as entradas viram lotes. Com o banco fora do ar descartamos as mais antigas (teto de <see cref="Capacity"/>), e a
/// falha de gravação NUNCA passa pelo logger: logar o erro do log geraria nova entrada, que falharia de novo, em laço.
/// </summary>
internal sealed class AppLogSink(IServiceScopeFactory scopes, TimeProvider clock) : BackgroundService, IAppLogSink
{
    private const int Capacity = 1_000;
    private const int BatchSize = 100;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    private static readonly AsyncLocal<bool> Writing = new();

    private readonly Channel<AppLog> _queue = Channel.CreateBounded<AppLog>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false });

    private readonly SemaphoreSlim _flushing = new(1, 1);
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    public void Capture(AppLog entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // O que nasce durante a própria gravação (ex.: aviso do EF) é descartado: logar a falha do log faria laço.
        if (!Writing.Value)
        {
            _queue.Writer.TryWrite(entry);
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushing.WaitAsync(cancellationToken);
        try
        {
            Writing.Value = true;
            var batch = new List<AppLog>(BatchSize);
            while (_queue.Reader.TryRead(out var entry))
            {
                batch.Add(entry);
                if (batch.Count >= BatchSize)
                {
                    await WriteAsync(batch, cancellationToken);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await WriteAsync(batch, cancellationToken);
            }

            await PurgeAsync(cancellationToken);
        }
        finally
        {
            Writing.Value = false;
            _flushing.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Desligamento: a última descarga acontece em StopAsync.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await FlushAsync(CancellationToken.None);
    }

    private async Task WriteAsync(List<AppLog> batch, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            db.AppLogs.AddRange(batch);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync($"[AppLogSink] falha ao gravar {batch.Count} log(s): {ex.Message}");
        }
    }

    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (now - _lastPurge < PurgeInterval)
        {
            return;
        }

        _lastPurge = now;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var limit = now - AppLogLevels.Retention;
            await db.AppLogs.Where(l => l.CreatedAt < limit).ExecuteDeleteAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync($"[AppLogSink] falha ao expurgar logs antigos: {ex.Message}");
        }
    }
}

internal sealed class AppLogQueries(FlorunaDbContext db) : IAppLogQueries
{
    public async Task<(IReadOnlyList<AppLog> Items, int Total, IReadOnlyList<string> Contexts)> ListAsync(
        AppLogFilter filter, int page, int limit, CancellationToken cancellationToken)
    {
        var query = db.AppLogs.AsNoTracking().AsQueryable();
        if (filter.Level is not null)
        {
            query = query.Where(l => l.Level == filter.Level);
        }

        if (filter.Context is not null)
        {
            query = query.Where(l => l.Context == filter.Context);
        }

        if (filter.Tenant is not null)
        {
            query = query.Where(l => l.TenantSlug == filter.Tenant);
        }

        if (filter.Text is not null)
        {
            var text = filter.Text;
            var like = $"%{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
            query = query.Where(l => EF.Functions.ILike(l.Message, like) || l.RequestId == text);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);

        // Os contextos conhecidos ignoram os filtros: servem para montar o seletor da tela.
        var contexts = await db.AppLogs.AsNoTracking().Where(l => l.Context != string.Empty).Select(l => l.Context).Distinct().ToListAsync(cancellationToken);
        contexts.Sort(StringComparer.Ordinal);
        return (items, total, contexts);
    }
}
