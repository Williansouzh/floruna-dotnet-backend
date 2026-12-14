using Floruna.Domain.Shipping;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Shipping;

internal sealed class ShippingLabelRepository(FlorunaDbContext db) : IShippingLabelRepository
{
    public Task<ShippingLabel?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken) => db.ShippingLabels.FirstOrDefaultAsync(l => l.OrderId == orderId, cancellationToken);

    public void Add(ShippingLabel label) => db.ShippingLabels.Add(label);
}
