using Floruna.Domain.Shipping;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Shipping;

internal sealed class ShippingConnectionRepository(FlorunaDbContext db) : IShippingConnectionRepository
{
    public Task<ShippingConnection?> GetAsync(CancellationToken cancellationToken) => db.ShippingConnections.FirstOrDefaultAsync(cancellationToken);

    public void Add(ShippingConnection connection) => db.ShippingConnections.Add(connection);

    public void Remove(ShippingConnection connection) => db.ShippingConnections.Remove(connection);

    public Task ReloadAsync(ShippingConnection connection, CancellationToken cancellationToken) => db.Entry(connection).ReloadAsync(cancellationToken);
}
