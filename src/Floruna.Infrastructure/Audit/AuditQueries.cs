using Floruna.Application.Audit;
using Floruna.Application.Catalog;
using Floruna.Domain.Identity;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Audit;

internal sealed class AuditQueries(FlorunaDbContext db) : IAuditQueries
{
    public async Task<(IReadOnlyList<AuditLogItem> Items, int Total)> ListAsync(int page, int limit, string? action, CancellationToken cancellationToken)
    {
        var query = db.AuditEntries.AsNoTracking();
        if (action is not null)
        {
            query = query.Where(a => a.Action == action);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);

        // E-mail de quem agiu: só da equipe DESTA loja (filtro global); suporte da plataforma fica sem e-mail.
        var actorIds = rows.Where(r => r.ActorId is not null).Select(r => new StaffUserId(r.ActorId!.Value)).Distinct().ToList();
        var emails = await db.StaffUsers.AsNoTracking().Where(u => actorIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Email }).ToListAsync(cancellationToken);
        var byId = emails.ToDictionary(u => u.Id.Value, u => u.Email.Value);

        return ([.. rows.Select(r => new AuditLogItem(
            r.Id.ToString(), r.Action, r.ActorId?.ToString(), r.ActorId is { } id && byId.TryGetValue(id, out var email) ? email : string.Empty,
            r.ActorRole, r.Entity, r.EntityId, r.Summary, [], r.Ip, r.ImpersonatedBy?.ToString(), CatalogMapping.Iso(r.CreatedAt)))], total);
    }
}
