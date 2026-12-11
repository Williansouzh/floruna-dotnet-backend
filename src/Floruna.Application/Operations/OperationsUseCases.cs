using System.Globalization;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Operations;
using Floruna.SharedKernel;

namespace Floruna.Application.Operations;

// ── Métricas RED do processo ──

public sealed record RouteMetricSnapshot(string Method, string Route, long Count, long ClientErrors, long ServerErrors, double ServerErrorRate, double AverageDurationMs, double MaxDurationMs);

public sealed record RequestTotals(long Total, long InFlight, long ClientErrors, long ServerErrors);

public sealed record AuthenticationFlow(long AdaptiveLockouts);

public sealed record PaymentInitializationFlow(long Failures, long Recoveries, long OfflineFallbacks);

public sealed record PaymentLedgerFlow(long WriteFailures, long Divergences, long ManualConfirmationAlerts);

public sealed record StockBalanceFlow(long WriteFailures, long Divergences, long ReconciliationDiscrepancies, long ReservationsExpired, long AllocationFailures);

public sealed record CriticalFlows(
    AuthenticationFlow Authentication, RouteMetricSnapshot? Checkout, RouteMetricSnapshot? PaymentWebhook, PaymentInitializationFlow PaymentInitialization,
    PaymentLedgerFlow PaymentLedger, StockBalanceFlow StockBalance);

public sealed record MemoryBytes(long Rss, long HeapUsed, long HeapTotal);

public sealed record OperationalSnapshot(
    string Scope, string Note, string StartedAt, long UptimeSeconds, RequestTotals Requests, CriticalFlows CriticalFlows, MemoryBytes MemoryBytes,
    IReadOnlyList<RouteMetricSnapshot> Routes);

/// <summary>
/// Contadores RED (taxa, erro, duração) do processo. Vivem na memória e reiniciam com a API; para série histórica
/// existe a exportação OpenTelemetry. O número de rotas rastreadas é limitado para a cardinalidade não crescer sem fim.
/// </summary>
public sealed class OperationalMetrics(TimeProvider clock)
{
    public const string CheckoutRoute = "/api/v1/orders";
    public const string PaymentWebhookRoute = "/api/v1/payments/webhook";

    private const int MaxTrackedRoutes = 200;
    private const string OverflowRoute = "OTHER /overflow";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, MutableRoute> _routes = [];
    private readonly DateTimeOffset _startedAt = clock.GetUtcNow();
    private long _totalRequests;
    private long _inFlight;
    private long _clientErrors;
    private long _serverErrors;
    private long _authLockouts;
    private long _paymentInitializationFailures;
    private long _paymentInitializationRecoveries;
    private long _paymentFallbacks;
    private long _paymentLedgerWriteFailures;
    private long _paymentLedgerDivergences;
    private long _paymentLedgerManualAlerts;
    private long _stockBalanceWriteFailures;
    private long _stockBalanceDivergences;
    private long _stockReconciliationDiscrepancies;
    private long _stockReservationsExpired;
    private long _stockAllocationFailures;

    public void AuthLockoutTriggered() => Interlocked.Increment(ref _authLockouts);

    public void PaymentInitializationFailed() => Interlocked.Increment(ref _paymentInitializationFailures);

    public void PaymentInitializationRecovered() => Interlocked.Increment(ref _paymentInitializationRecoveries);

    public void PaymentFallbackUsed() => Interlocked.Increment(ref _paymentFallbacks);

    public void PaymentLedgerWriteFailed() => Interlocked.Increment(ref _paymentLedgerWriteFailures);

    public void PaymentLedgerDivergenceDetected() => Interlocked.Increment(ref _paymentLedgerDivergences);

    public void PaymentLedgerManualConfirmationAlerted() => Interlocked.Increment(ref _paymentLedgerManualAlerts);

    public void StockBalanceWriteFailed() => Interlocked.Increment(ref _stockBalanceWriteFailures);

    public void StockBalanceDivergenceDetected() => Interlocked.Increment(ref _stockBalanceDivergences);

    public void StockReconciliationDiscrepancyFound(long count = 1) => Interlocked.Add(ref _stockReconciliationDiscrepancies, count);

    public void StockReservationExpired(long count = 1) => Interlocked.Add(ref _stockReservationsExpired, count);

    public void StockAllocationFailed() => Interlocked.Increment(ref _stockAllocationFailures);

    public void RequestStarted()
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Increment(ref _inFlight);
    }

    public void RequestCompleted(string method, string route, int statusCode, double durationMs)
    {
        // Nunca abaixo de zero, mesmo que o fim chegue sem o começo.
        if (Interlocked.Decrement(ref _inFlight) < 0)
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }

        var server = statusCode >= 500;
        var client = !server && statusCode >= 400;
        if (server)
        {
            Interlocked.Increment(ref _serverErrors);
        }
        else if (client)
        {
            Interlocked.Increment(ref _clientErrors);
        }

        lock (_gate)
        {
            var key = $"{method} {route}";
            if (!_routes.ContainsKey(key) && _routes.Count >= MaxTrackedRoutes - 1)
            {
                key = OverflowRoute;
            }

            if (!_routes.TryGetValue(key, out var metric))
            {
                metric = key == OverflowRoute ? new MutableRoute("OTHER", "/overflow") : new MutableRoute(method, route);
                _routes[key] = metric;
            }

            metric.Count++;
            metric.ServerErrors += server ? 1 : 0;
            metric.ClientErrors += client ? 1 : 0;
            metric.TotalDurationMs += durationMs;
            metric.MaxDurationMs = Math.Max(metric.MaxDurationMs, durationMs);
        }
    }

    public OperationalSnapshot Snapshot()
    {
        List<RouteMetricSnapshot> routes;
        lock (_gate)
        {
            routes = [.. _routes.Values.Select(r => r.ToSnapshot()).OrderByDescending(r => r.Count)];
        }

        var now = clock.GetUtcNow();
        var gc = GC.GetGCMemoryInfo();
        return new OperationalSnapshot(
            "process",
            "Contadores reiniciam quando o processo da API reinicia.",
            CatalogMapping.Iso(_startedAt),
            Math.Max(0, (long)(now - _startedAt).TotalSeconds),
            new RequestTotals(Read(ref _totalRequests), Read(ref _inFlight), Read(ref _clientErrors), Read(ref _serverErrors)),
            new CriticalFlows(
                new AuthenticationFlow(Read(ref _authLockouts)),
                routes.Find(r => r.Method == "POST" && r.Route == CheckoutRoute),
                routes.Find(r => r.Method == "POST" && r.Route == PaymentWebhookRoute),
                new PaymentInitializationFlow(Read(ref _paymentInitializationFailures), Read(ref _paymentInitializationRecoveries), Read(ref _paymentFallbacks)),
                new PaymentLedgerFlow(Read(ref _paymentLedgerWriteFailures), Read(ref _paymentLedgerDivergences), Read(ref _paymentLedgerManualAlerts)),
                new StockBalanceFlow(
                    Read(ref _stockBalanceWriteFailures), Read(ref _stockBalanceDivergences), Read(ref _stockReconciliationDiscrepancies),
                    Read(ref _stockReservationsExpired), Read(ref _stockAllocationFailures))),
            new MemoryBytes(Environment.WorkingSet, GC.GetTotalMemory(false), gc.TotalCommittedBytes),
            routes);
    }

    private static long Read(ref long value) => Interlocked.Read(ref value);

    private sealed class MutableRoute(string method, string route)
    {
        public long Count { get; set; }

        public long ClientErrors { get; set; }

        public long ServerErrors { get; set; }

        public double TotalDurationMs { get; set; }

        public double MaxDurationMs { get; set; }

        public RouteMetricSnapshot ToSnapshot() => new(
            method, route, Count, ClientErrors, ServerErrors,
            Math.Round(ServerErrors / (double)Count, 4), Math.Round(TotalDurationMs / Count, 2), Math.Round(MaxDurationMs, 2));
    }
}

public sealed record GetOperationalMetricsQuery : IQuery<OperationalSnapshot>;

internal sealed class OperationalMetricsHandler(OperationalMetrics metrics) : IQueryHandler<GetOperationalMetricsQuery, OperationalSnapshot>
{
    public Task<Result<OperationalSnapshot>> Handle(GetOperationalMetricsQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(metrics.Snapshot()));
}

// ── Logs de aplicação ──

public sealed record AppLogResponse(string Id, string Level, string Context, string Message, string Stack, string TenantSlug, string RequestId, string CreatedAt)
{
    public static AppLogResponse From(AppLog l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return new(l.Id.ToString(), l.Level, l.Context, l.Message, l.Stack, l.TenantSlug, l.RequestId, CatalogMapping.Iso(l.CreatedAt));
    }
}

public sealed record AppLogPage(IReadOnlyList<AppLogResponse> Items, int Total, int Pages, IReadOnlyList<string> Contexts);

public sealed record AppLogFilter(string? Level, string? Context, string? Tenant, string? Text);

/// <summary>Destino dos avisos e erros (gravação assíncrona em lote, que nunca derruba quem logou).</summary>
public interface IAppLogSink
{
    void Capture(AppLog entry);

    /// <summary>Grava agora o que estiver na fila (a gravação normal acontece em lote, a cada poucos segundos).</summary>
    Task FlushAsync(CancellationToken cancellationToken);
}

public interface IAppLogQueries
{
    Task<(IReadOnlyList<AppLog> Items, int Total, IReadOnlyList<string> Contexts)> ListAsync(AppLogFilter filter, int page, int limit, CancellationToken cancellationToken);
}

public sealed record ListAppLogsQuery(string? Page, string? Limit, string? Level, string? Context, string? Tenant, string? Text) : IQuery<AppLogPage>;

internal sealed class AppLogHandlers(IAppLogQueries queries) : IQueryHandler<ListAppLogsQuery, AppLogPage>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public async Task<Result<AppLogPage>> Handle(ListAppLogsQuery request, CancellationToken cancellationToken)
    {
        var page = (int)Math.Clamp(Number(request.Page, 1), 1, int.MaxValue);
        var limit = (int)Math.Clamp(Number(request.Limit, DefaultLimit), 1, MaxLimit);
        var text = request.Text?.Trim();
        var filter = new AppLogFilter(
            AppLogLevels.All.Contains(request.Level ?? string.Empty) ? request.Level : null,
            string.IsNullOrEmpty(request.Context) ? null : request.Context,
            string.IsNullOrWhiteSpace(request.Tenant) ? null : request.Tenant.Trim().ToLowerInvariant(),
            string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, 200)]);

        var (items, total, contexts) = await queries.ListAsync(filter, page, limit, cancellationToken);
        return new AppLogPage([.. items.Select(AppLogResponse.From)], total, (int)Math.Ceiling(total / (double)limit), contexts);
    }

    /// <summary>Equivalente a <c>Number(v) || padrão</c> do Nest: texto que não é número, ou zero, cai no padrão.</summary>
    private static long Number(string? value, long fallback) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) && (long)parsed != 0 ? (long)parsed : fallback;
}
