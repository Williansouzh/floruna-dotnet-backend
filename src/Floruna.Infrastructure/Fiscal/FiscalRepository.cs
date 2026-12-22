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

    public void Add(FiscalXml xml) => db.FiscalXmls.Add(xml);

    public Task<bool> HasXmlAsync(string chave, CancellationToken cancellationToken) => db.FiscalXmls.AnyAsync(x => x.Chave == chave, cancellationToken);

    public Task<FiscalXml?> XmlOfAsync(string chave, CancellationToken cancellationToken) => db.FiscalXmls.FirstOrDefaultAsync(x => x.Chave == chave, cancellationToken);

    public Task<FiscalXml?> LatestXmlAsync(Guid orderId, CancellationToken cancellationToken) =>
        db.FiscalXmls.AsNoTracking().Where(x => x.OrderId == orderId).OrderByDescending(x => x.AuthorizedAt).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<FiscalArchiveRow>> ArchiveAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var stored = await db.FiscalXmls.AsNoTracking().Where(x => x.AuthorizedAt >= from && x.AuthorizedAt < to)
            .OrderBy(x => x.AuthorizedAt)
            // Vigente é só a nota que o documento do pedido ainda aponta como autorizada; as outras foram canceladas.
            .Select(x => new FiscalArchiveRow(x.Chave, x.Xml, !db.FiscalDocuments.Any(d => d.Chave == x.Chave && d.Status == FiscalStatuses.Autorizada), x.CancellationXml))
            .ToListAsync(cancellationToken);
        var missing = await db.FiscalDocuments.AsNoTracking()
            .Where(d => d.AuthorizedAt >= from && d.AuthorizedAt < to && d.Chave != "" && !db.FiscalXmls.Any(x => x.Chave == d.Chave))
            .Select(d => new FiscalArchiveRow(d.Chave, null, d.Status != FiscalStatuses.Autorizada, null))
            .ToListAsync(cancellationToken);
        return [.. stored, .. missing];
    }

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
