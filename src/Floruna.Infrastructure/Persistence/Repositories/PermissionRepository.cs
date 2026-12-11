using Floruna.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Persistence.Repositories;

internal sealed class PermissionGrantRepository(FlorunaDbContext db) : IPermissionGrantRepository
{
    public async Task<IReadOnlyList<PermissionGrant>> ListForUserAsync(StaffUserId userId, CancellationToken cancellationToken) =>
        await db.Set<PermissionGrant>().AsNoTracking().Where(g => g.UserId == userId).OrderBy(g => g.Capability).ToListAsync(cancellationToken);

    public Task<PermissionGrant?> GetAsync(StaffUserId userId, string capability, CancellationToken cancellationToken) =>
        db.Set<PermissionGrant>().FirstOrDefaultAsync(g => g.UserId == userId && g.Capability == capability, cancellationToken);

    public void Add(PermissionGrant grant) => db.Set<PermissionGrant>().Add(grant);

    public void Remove(PermissionGrant grant) => db.Set<PermissionGrant>().Remove(grant);

    public Task RemoveAllForUserAsync(StaffUserId userId, CancellationToken cancellationToken) =>
        db.Set<PermissionGrant>().Where(g => g.UserId == userId).ExecuteDeleteAsync(cancellationToken);
}
