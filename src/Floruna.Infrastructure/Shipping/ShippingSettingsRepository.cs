using Floruna.Domain.Shipping;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Shipping;

internal sealed class ShippingSettingsRepository(FlorunaDbContext db) : IShippingSettingsRepository
{
    public Task<ShippingSettings?> GetAsync(CancellationToken cancellationToken) => db.ShippingSettings.FirstOrDefaultAsync(cancellationToken);

    public void Add(ShippingSettings settings) => db.ShippingSettings.Add(settings);
}
