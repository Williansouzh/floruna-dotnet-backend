using Floruna.Application.Abstractions;
using Floruna.Application.Compositions;
using Floruna.Domain.Catalog;
using Floruna.Domain.Compositions;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Compositions;

internal sealed class CompositionRepository(FlorunaDbContext db, ITenantContext tenantContext) : ICompositionRepository
{
    public void Add(CompositionTemplate template) => db.CompositionTemplates.Add(template);

    public void Add(CompositionVersion version) => db.CompositionVersions.Add(version);

    public Task<CompositionTemplate?> GetTemplateAsync(Guid id, CancellationToken cancellationToken) =>
        db.CompositionTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public async Task<CompositionTemplate?> GetTemplateForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Trava de linha exige transação: use IUnitOfWork.ExecuteInTransactionAsync.");
        }

        var tenant = tenantContext.RequiredTenantId.Value;
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM composition_templates WHERE id = {id} AND tenant_id = {tenant} FOR UPDATE", cancellationToken);
        return await db.CompositionTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
    }

    public Task<CompositionTemplate?> GetTemplateByVariantAsync(string variantId, CancellationToken cancellationToken) =>
        db.CompositionTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.VariantId == variantId, cancellationToken);

    public Task<CompositionVersion?> GetVersionAsync(Guid id, CancellationToken cancellationToken) =>
        db.CompositionVersions.FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

    public async Task<VariantRef?> FindVariantAsync(string variantId, CancellationToken cancellationToken)
    {
        if (!VariantId.IsValid(variantId))
        {
            return null;
        }

        var id = new VariantId(variantId);
        var product = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Variants.Any(v => v.Id == id), cancellationToken);
        var variant = product?.Variants.FirstOrDefault(v => v.Id == id);
        return product is null || variant is null ? null : new VariantRef(product.Id.Value, variant.Id.Value, variant.IsActive);
    }

    public async Task<bool> SetVariantProductionPolicyAsync(string variantId, string policy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = new VariantId(variantId);
        var product = await db.Products.FirstOrDefaultAsync(p => p.Variants.Any(v => v.Id == id), cancellationToken);
        return product is not null && product.SetVariantProductionPolicy(variantId, policy, now).IsSuccess;
    }

    public async Task<IReadOnlyList<InventoryItemRef>> GetItemsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await db.InventoryItems.AsNoTracking().Where(i => ids.Contains(i.Id))
            .Select(i => new InventoryItemRef(i.Id, i.Name, i.Type, i.Unit, i.IsActive)).ToListAsync(cancellationToken);
}

internal sealed class CompositionQueries(FlorunaDbContext db) : ICompositionQueries
{
    public async Task<(IReadOnlyList<CompositionResponse> Items, int Total)> ListAsync(int page, int limit, CancellationToken cancellationToken)
    {
        var total = await db.CompositionTemplates.CountAsync(cancellationToken);
        var items = await db.CompositionTemplates.AsNoTracking().OrderByDescending(t => t.UpdatedAt).ThenByDescending(t => t.Id)
            .Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return ([.. items.Select(CompositionResponse.From)], total);
    }
}
