using Floruna.Application.Fiscal;
using Floruna.Domain.Catalog;
using Floruna.Domain.Fiscal;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Fiscal;

internal sealed class FiscalRepository(FlorunaDbContext db) : IFiscalRepository
{
    public Task<FiscalProfile?> GetProfileAsync(CancellationToken cancellationToken) => db.FiscalProfiles.FirstOrDefaultAsync(cancellationToken);

    public void Add(FiscalProfile profile) => db.FiscalProfiles.Add(profile);

    public Task<FiscalDocument?> GetDocumentAsync(Guid orderId, CancellationToken cancellationToken) =>
        db.FiscalDocuments.FirstOrDefaultAsync(d => d.OrderId == orderId, cancellationToken);

    public void Add(FiscalDocument document) => db.FiscalDocuments.Add(document);

    public Task<int> CountIncompleteActiveProductsAsync(CancellationToken cancellationToken) =>
        db.Products.CountAsync(
            p => p.IsActive && (p.Fiscal.Ncm == "" || p.Fiscal.Cfop == "" || p.Fiscal.Origem == "" || p.Fiscal.Unidade == "" || (p.Fiscal.Csosn == "" && p.Fiscal.Cst == "")),
            cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, ProductFiscal>> ProductFiscalAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken)
    {
        var ids = productIds.Select(id => new ProductId(id)).ToList();
        var rows = await db.Products.Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.Fiscal }).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id.Value, r => r.Fiscal);
    }
}
