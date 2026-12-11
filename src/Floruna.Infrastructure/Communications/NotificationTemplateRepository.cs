using Floruna.Application.Abstractions;
using Floruna.Application.Communications;
using Floruna.Domain.Communications;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Communications;

internal sealed class NotificationTemplateRepository(FlorunaDbContext db, ITenantContext tenantContext, TimeProvider clock) : INotificationTemplateRepository
{
    public void Add(NotificationTemplate template) => db.NotificationTemplates.Add(template);

    public async Task<NotificationTemplate> EnsureActiveAsync(string key, CancellationToken cancellationToken)
    {
        var existing = await db.NotificationTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Key == key && t.Active, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var created = NotificationTemplate.CreateDefault(tenantContext.RequiredTenantId, key, clock.GetUtcNow());
        db.NotificationTemplates.Add(created);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return created;
        }
        catch (UniqueConstraintViolationException)
        {
            // Corrida na primeira consulta: a outra requisição criou a v1.
            db.Entry(created).State = EntityState.Detached;
            return await db.NotificationTemplates.AsNoTracking().FirstAsync(t => t.Key == key && t.Active, cancellationToken);
        }
    }

    public async Task<NotificationTemplate> LockActiveAsync(string key, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Trava de linha exige transação: use IUnitOfWork.ExecuteInTransactionAsync.");
        }

        var tenant = tenantContext.RequiredTenantId.Value;

        // Quem esperava a trava acorda com a linha já desativada (a versão ativa mudou): o filtro não casa mais.
        // Nesse caso trava a NOVA versão ativa, até conseguir; senão duas publicações partiriam da mesma versão.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var locked = await db.Database
                .SqlQuery<int>($"SELECT 1 AS \"Value\" FROM notification_templates WHERE tenant_id = {tenant} AND key = {key} AND active FOR UPDATE")
                .ToListAsync(cancellationToken);
            if (locked.Count > 0)
            {
                return await db.NotificationTemplates.FirstAsync(t => t.Key == key && t.Active, cancellationToken);
            }
        }

        throw new InvalidOperationException("Não foi possível travar a versão ativa do texto.");
    }

    public async Task<IReadOnlyList<NotificationTemplate>> VersionsAsync(string key, int limit, CancellationToken cancellationToken) =>
        await db.NotificationTemplates.AsNoTracking().Where(t => t.Key == key).OrderByDescending(t => t.Version).Take(limit).ToListAsync(cancellationToken);
}
