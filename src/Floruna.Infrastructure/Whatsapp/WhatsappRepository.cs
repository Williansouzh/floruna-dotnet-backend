using Floruna.Application.Whatsapp;
using Floruna.Domain.Whatsapp;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Whatsapp;

internal sealed class WhatsappRepository(FlorunaDbContext db) : IWhatsappRepository
{
    public void Add(WhatsappConfig config) => db.WhatsappConfigs.Add(config);

    public Task<WhatsappConfig?> GetAsync(CancellationToken cancellationToken) => db.WhatsappConfigs.FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<ConversationRef>> ListConversationsAsync(string? state, int limit, CancellationToken cancellationToken) =>
        await db.ConversationRefs.AsNoTracking()
            .Where(c => state == null || c.State == state)
            .OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id)
            .Take(limit).ToListAsync(cancellationToken);
}
