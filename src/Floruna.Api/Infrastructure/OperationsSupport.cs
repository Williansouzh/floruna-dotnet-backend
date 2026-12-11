using Floruna.Application.Abstractions;
using Floruna.Application.Operations;
using Floruna.Domain.Operations;

namespace Floruna.Api.Infrastructure;

/// <summary>Conta cada requisição nos contadores RED (<c>GET /operations/metrics</c>), pela rota do endpoint, não pela URL.</summary>
internal sealed class RequestMetricsMiddleware(RequestDelegate next, OperationalMetrics metrics, TimeProvider clock)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var started = clock.GetTimestamp();
        metrics.RequestStarted();
        try
        {
            await next(context);
        }
        finally
        {
            // A rota casada mantém a cardinalidade baixa (/orders/{id}, e não um item por pedido); sem rota, um balde só.
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            route = route is null ? "unmatched" : "/" + route.TrimStart('/');
            var status = context.Response.StatusCode;
            var failed = context.Response.HasStarted is false && status < 400 && context.RequestAborted.IsCancellationRequested;
            metrics.RequestCompleted(context.Request.Method, route, failed ? 499 : status, clock.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

/// <summary>
/// Leva avisos e erros (<c>Warning</c> para cima) à fila de logs persistidos, com a loja e o id da requisição ativos.
/// Desligável com <c>APP_LOG_PERSIST=false</c>. Ignora o que o próprio EF/Npgsql loga e o que nasce durante a gravação:
/// se o banco cai, logar a falha do log geraria mais log, em laço.
/// </summary>
internal sealed class AppLogLoggerProvider(IAppLogSink sink, IHttpContextAccessor http, IConfiguration configuration, TimeProvider clock) : ILoggerProvider
{
    private readonly bool _persist = !string.Equals(configuration["APP_LOG_PERSIST"], "false", StringComparison.OrdinalIgnoreCase);

    public ILogger CreateLogger(string categoryName) =>
        _persist && !IsIgnored(categoryName) ? new AppLogLogger(categoryName, sink, http, clock) : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose()
    {
    }

    private static bool IsIgnored(string category) =>
        category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
        || category.StartsWith("Npgsql", StringComparison.Ordinal)
        || category.StartsWith("Floruna.Infrastructure.Operations", StringComparison.Ordinal);

    private sealed class AppLogLogger(string category, IAppLogSink sink, IHttpContextAccessor http, TimeProvider clock) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Warning or LogLevel.Error or LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var context = http.HttpContext;
            var tenant = context?.RequestServices.GetService<ITenantContext>()?.Tenant?.Slug;
            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is not null)
            {
                message = exception.Message;
            }

            var level = logLevel switch
            {
                LogLevel.Warning => AppLogLevels.Warn,
                LogLevel.Error => AppLogLevels.Error,
                _ => AppLogLevels.Fatal,
            };
            sink.Capture(AppLog.Record(level, category, message, exception?.ToString(), tenant, context?.TraceIdentifier, clock.GetUtcNow()));
        }
    }
}
