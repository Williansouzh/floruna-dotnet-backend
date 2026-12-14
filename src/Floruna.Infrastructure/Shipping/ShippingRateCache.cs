using Floruna.Application.Shipping;
using Microsoft.Extensions.Caching.Memory;

namespace Floruna.Infrastructure.Shipping;

/// <summary>Cache em memória das tarifas (por réplica). A chave já inclui a loja (a conta de cada uma tem preço próprio), o ambiente e a embalagem.</summary>
internal sealed class ShippingRateCache(IMemoryCache cache) : IShippingRateCache
{
    public bool TryGet(string key, out IReadOnlyList<MelhorEnvioRate> rates)
    {
        if (cache.TryGetValue("shipping-rates:" + key, out IReadOnlyList<MelhorEnvioRate>? found) && found is not null)
        {
            rates = found;
            return true;
        }

        rates = [];
        return false;
    }

    public void Set(string key, IReadOnlyList<MelhorEnvioRate> rates, TimeSpan ttl) => cache.Set("shipping-rates:" + key, rates, ttl);
}
