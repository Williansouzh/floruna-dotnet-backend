using Floruna.Application.Privacy;
using Floruna.Domain.Customers;
using Floruna.Domain.Ordering;
using Floruna.Domain.Workshops;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Privacy;

internal sealed class PrivacyStore(FlorunaDbContext db) : IPrivacyStore
{
    public Task<Customer?> FindCustomerAsync(Guid id, CancellationToken cancellationToken)
    {
        var customerId = new CustomerId(id);
        return db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken);
    }

    public Task<Customer?> FindCustomerByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var value = Email.FromPersistence(email);
        return db.Customers.FirstOrDefaultAsync(c => c.Email == value, cancellationToken);
    }

    public async Task<IReadOnlyList<Order>> OrdersAsync(OrderMatch match, int limit, bool track, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(match);
        var customerId = match.CustomerId;
        var email = match.Email;
        var phone = match.Phone;
        var query = (track ? db.Orders : db.Orders.AsNoTracking())
            .Where(o => (customerId != null && o.CustomerId == customerId) || (email != null && o.Customer.Email == email) || (phone != null && o.Customer.Phone == phone))
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id);
        return await query.Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkshopRegistration>> RegistrationsAsync(string? email, string? phone, int limit, bool track, CancellationToken cancellationToken)
    {
        if (email is null && phone is null)
        {
            return [];
        }

        var query = (track ? db.WorkshopRegistrations : db.WorkshopRegistrations.AsNoTracking())
            .Where(r => (email != null && r.Email == email) || (phone != null && r.Phone == phone))
            .OrderByDescending(r => r.Id);
        return await query.Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<int> AnonymizeLoyaltyAsync(IReadOnlyCollection<string> emails, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(emails);
        if (emails.Count == 0)
        {
            return 0;
        }

        var accounts = await db.LoyaltyAccounts.Include(a => a.ActiveCredits.Where(e => e.Remaining > 0))
            .Where(a => emails.Contains(a.Email)).ToListAsync(cancellationToken);
        foreach (var account in accounts)
        {
            account.Anonymize();
        }

        return accounts.Count;
    }

    public void Remove(Customer customer) => db.Customers.Remove(customer);

    public void Remove(IEnumerable<WorkshopRegistration> registrations) => db.WorkshopRegistrations.RemoveRange(registrations);
}
