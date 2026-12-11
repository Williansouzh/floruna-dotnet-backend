using Floruna.Application.Crm;
using Floruna.Domain.Crm;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Crm;

internal sealed class CrmRepository(FlorunaDbContext db) : ICrmRepository
{
    public void Add(CustomerReminder reminder) => db.CustomerReminders.Add(reminder);

    public Task<CustomerReminder?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        db.CustomerReminders.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<CrmOrderFact>> PaidOrdersWithEmailAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Orders.AsNoTracking()
            .Where(o => o.PaymentStatus == "approved" && o.Customer.Email != null && o.Customer.Email != "")
            .Select(o => new { o.Customer.Email, o.Customer.Name, o.Customer.Phone, o.TotalCents, o.CreatedAt })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(o => new CrmOrderFact(o.Email!, o.Name, o.Phone, o.TotalCents, o.CreatedAt))];
    }

    public async Task<IReadOnlyList<CustomerReminder>> ActiveRemindersAsync(CancellationToken cancellationToken) =>
        await db.CustomerReminders.AsNoTracking().Where(r => r.Active).OrderBy(r => r.NextDate).Take(100).ToListAsync(cancellationToken);
}
