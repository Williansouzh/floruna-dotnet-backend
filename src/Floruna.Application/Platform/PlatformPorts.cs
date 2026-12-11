using Floruna.Domain.Platform;
using Floruna.SharedKernel;

namespace Floruna.Application.Platform;

public sealed record TenantCounts(int Products, int Orders, int Admins, int OrdersThisMonth)
{
    public static readonly TenantCounts Empty = new(0, 0, 0, 0);
}

/// <param name="MrrCents">Receita recorrente mensal estimada (plano pago x preço), em centavos.</param>
public sealed record PlatformSummary(int Tenants, int ProTenants, int Orders, int OrdersThisMonth, int Trials, int PastDue, int NewLast30d, long MrrCents);

/// <summary>
/// Leituras e operações de PLATAFORMA (várias lojas) e contagens da loja atual. Separado dos repositórios por
/// agregado porque aqui o filtro por loja é, por desenho, contornado em alguns métodos (ver ADR 0002).
/// </summary>
public interface IPlatformQueries
{
    // ── Loja atual (filtradas pelo tenant do contexto) ──

    Task<int> CountProductsAsync(CancellationToken cancellationToken);

    Task<int> CountActiveProductsAsync(CancellationToken cancellationToken);

    Task<int> CountOrdersSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Desativa (sem apagar) os produtos ativos além de <paramref name="keep"/>, mantendo os mais novos.</summary>
    Task<int> DeactivateExcessProductsAsync(int keep, CancellationToken cancellationToken);

    // ── Plataforma (todas as lojas) ──

    Task<int> CountReferralsAsync(TenantId tenantId, CancellationToken cancellationToken);

    Task<int> CountLiveStoresAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<(IReadOnlyList<Tenant> Items, int Total)> ListTenantsAsync(int page, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<TenantId, TenantCounts>> CountsByTenantAsync(IReadOnlyCollection<TenantId> ids, DateTimeOffset monthStart, CancellationToken cancellationToken);

    Task<PlatformSummary> SummaryAsync(DateTimeOffset now, DateTimeOffset monthStart, IReadOnlyDictionary<TenantPlan, long> prices, CancellationToken cancellationToken);

    /// <summary>Domínios VERIFICADOS de lojas ativas, em ordem alfabética (consumidos pelo emissor de TLS).</summary>
    Task<(IReadOnlyList<Tenant> Items, int Total)> ListVerifiedDomainsAsync(int page, int limit, CancellationToken cancellationToken);

    /// <summary>Exclusão definitiva: apaga TODAS as linhas da loja (tabelas descobertas pelo esquema) e a própria loja.</summary>
    Task<IReadOnlyDictionary<string, int>> PurgeTenantAsync(TenantId tenantId, CancellationToken cancellationToken);
}
