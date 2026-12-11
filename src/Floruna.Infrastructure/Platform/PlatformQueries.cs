using Floruna.Application.Platform;
using Floruna.Domain.Catalog;
using Floruna.Domain.Identity;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Platform;

/// <summary>
/// Consultas de plataforma. Os métodos "da loja atual" respeitam o filtro por loja; os "da plataforma" o contornam
/// (<c>IgnoreQueryFilters</c>) de propósito: só o superadmin chega aqui (autorização no controller) e cada consulta
/// declara a loja ou o agregado que lê. Arquivo na allowlist do teste de arquitetura.
/// </summary>
internal sealed class PlatformQueries(FlorunaDbContext db) : IPlatformQueries
{
    public Task<int> CountProductsAsync(CancellationToken cancellationToken) => db.Products.CountAsync(cancellationToken);

    public Task<int> CountActiveProductsAsync(CancellationToken cancellationToken) => db.Products.CountAsync(p => p.IsActive, cancellationToken);

    public Task<int> CountOrdersSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        db.Orders.CountAsync(o => o.CreatedAt >= since, cancellationToken);

    public async Task<int> DeactivateExcessProductsAsync(int keep, CancellationToken cancellationToken)
    {
        // Mantém os mais novos ativos (mesma regra do Nest): os mais antigos além do teto são desativados.
        var excess = db.Products.Where(p => p.IsActive).OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Skip(keep).Select(p => p.Id);
        return await db.Products.Where(p => excess.Contains(p.Id)).ExecuteUpdateAsync(set => set.SetProperty(p => p.IsActive, false), cancellationToken);
    }

    public Task<int> CountReferralsAsync(TenantId tenantId, CancellationToken cancellationToken) =>
        db.Tenants.CountAsync(t => t.ReferredByTenantId == tenantId, cancellationToken);

    public Task<int> CountLiveStoresAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Tenants.CountAsync(t => t.Status == TenantStatus.Active && t.GoLiveAt != null && t.GoLiveAt <= now, cancellationToken);

    public async Task<(IReadOnlyList<Tenant> Items, int Total)> ListTenantsAsync(int page, int limit, CancellationToken cancellationToken)
    {
        var items = await db.Tenants.AsNoTracking().OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)
            .Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return (items, await db.Tenants.CountAsync(cancellationToken));
    }

    public async Task<IReadOnlyDictionary<TenantId, TenantCounts>> CountsByTenantAsync(IReadOnlyCollection<TenantId> ids, DateTimeOffset monthStart, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<TenantId, TenantCounts>();
        }

        // Só as lojas da página: abrir a plataforma não varre estatística de todos os tenants.
        var products = await db.Products.IgnoreQueryFilters().Where(p => ids.Contains(p.TenantId)).GroupBy(p => p.TenantId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(cancellationToken);
        var orders = await db.Orders.IgnoreQueryFilters().Where(o => ids.Contains(o.TenantId)).GroupBy(o => o.TenantId)
            .Select(g => new { g.Key, N = g.Count(), Month = g.Count(o => o.CreatedAt >= monthStart) }).ToListAsync(cancellationToken);
        var admins = await db.StaffUsers.IgnoreQueryFilters().Where(u => ids.Contains(u.TenantId)).GroupBy(u => u.TenantId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(cancellationToken);

        return ids.ToDictionary(
            id => id,
            id => new TenantCounts(
                products.FirstOrDefault(x => x.Key == id)?.N ?? 0,
                orders.FirstOrDefault(x => x.Key == id)?.N ?? 0,
                admins.FirstOrDefault(x => x.Key == id)?.N ?? 0,
                orders.FirstOrDefault(x => x.Key == id)?.Month ?? 0));
    }

    public async Task<PlatformSummary> SummaryAsync(DateTimeOffset now, DateTimeOffset monthStart, IReadOnlyDictionary<TenantPlan, long> prices, CancellationToken cancellationToken)
    {
        var last30 = now.AddDays(-30);
        var byPlan = await db.Tenants.Where(t => t.Plan != TenantPlan.Free).GroupBy(t => t.Plan).Select(g => new { Plan = g.Key, N = g.Count() }).ToListAsync(cancellationToken);
        return new PlatformSummary(
            await db.Tenants.CountAsync(cancellationToken),
            byPlan.Sum(x => x.N),
            await db.Orders.IgnoreQueryFilters().CountAsync(cancellationToken),
            await db.Orders.IgnoreQueryFilters().CountAsync(o => o.CreatedAt >= monthStart, cancellationToken),
            await db.Tenants.CountAsync(t => t.Plan == TenantPlan.Free && t.TrialEndsAt > now, cancellationToken),
            await db.Tenants.CountAsync(t => t.PastDueSince != null && t.Plan != TenantPlan.Free, cancellationToken),
            await db.Tenants.CountAsync(t => t.CreatedAt >= last30, cancellationToken),
            byPlan.Sum(x => prices.GetValueOrDefault(x.Plan) * x.N));
    }

    public async Task<(IReadOnlyList<Tenant> Items, int Total)> ListVerifiedDomainsAsync(int page, int limit, CancellationToken cancellationToken)
    {
        var query = db.Tenants.AsNoTracking().Where(t => t.CustomDomain != null && t.CustomDomainVerified && t.Status == TenantStatus.Active);
        var items = await query.OrderBy(t => t.CustomDomain).ThenBy(t => t.Id).Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return (items, await query.CountAsync(cancellationToken));
    }

    public async Task<IReadOnlyDictionary<string, int>> PurgeTenantAsync(TenantId tenantId, CancellationToken cancellationToken)
    {
        // Tabelas DESCOBERTAS (toda tabela com tenant_id): módulo novo entra na cascata sem lista para esquecer de atualizar.
        var tables = await db.Database.SqlQueryRaw<string>(
            "SELECT table_name AS \"Value\" FROM information_schema.columns WHERE column_name = 'tenant_id' AND table_schema = 'public'")
            .ToListAsync(cancellationToken);
        var deleted = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            deleted.Clear();
            var pending = tables.Where(t => System.Text.RegularExpressions.Regex.IsMatch(t, "^[a-z_][a-z0-9_]*$")).ToList();
            for (var pass = 0; pending.Count > 0 && pass < 20; pass++)
            {
                var failed = new List<string>();
                foreach (var table in pending)
                {
                    await db.Database.ExecuteSqlRawAsync("SAVEPOINT purge_tenant", cancellationToken);
                    try
                    {
#pragma warning disable EF1002 // identificador vindo do information_schema e validado acima; o valor vai como parâmetro
                        var count = await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\" WHERE tenant_id = {{0}}", [tenantId.Value], cancellationToken);
#pragma warning restore EF1002
                        await db.Database.ExecuteSqlRawAsync("RELEASE SAVEPOINT purge_tenant", cancellationToken);
                        if (count > 0)
                        {
                            deleted[table] = count;
                        }
                    }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.ForeignKeyViolation)
                    {
                        // A ordem das chaves estrangeiras se resolve em passadas: o que falha volta na seguinte.
                        await db.Database.ExecuteSqlRawAsync("ROLLBACK TO SAVEPOINT purge_tenant", cancellationToken);
                        failed.Add(table);
                    }
                }

                pending = failed;
            }

            // A loja sai por último: se a cascata falhar no meio, ela continua resolvível/suspensa e a operação se repete.
            await db.Database.ExecuteSqlAsync($"DELETE FROM tenants WHERE id = {tenantId.Value}", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
        db.ChangeTracker.Clear();
        return deleted;
    }
}
