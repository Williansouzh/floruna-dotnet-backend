using Floruna.Application.Fiscal;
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
}
