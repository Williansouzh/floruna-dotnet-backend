using Floruna.SharedKernel;

namespace Floruna.Domain.Storefront;

/// <summary>
/// Configurações da vitrine que o "arranjo do dia" lê: qual produto e até que hora (no relógio DA LOJA) ainda
/// dá tempo de entregar hoje. Uma linha por loja. Quem grava é o comando <c>SetDailyPickCommand</c>
/// (o PUT de configurações da loja deve despachá-lo).
/// </summary>
public sealed class StorefrontSettings : Entity<Guid>, ITenantOwned
{
    public const int DefaultCutoffHour = 16;

    private StorefrontSettings()
        : base(Guid.Empty)
    {
    }

    public StorefrontSettings(TenantId tenantId)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        CutoffHour = DefaultCutoffHour;
    }

    public TenantId TenantId { get; private set; }

    public Guid? DailyPickProductId { get; private set; }

    public int CutoffHour { get; private set; }

    public Result Set(Guid? dailyPickProductId, int? cutoffHour)
    {
        if (cutoffHour is < 0 or > 23)
        {
            return Error.Validation("VALIDATION_ERROR", "A hora de corte deve estar entre 0 e 23.");
        }

        DailyPickProductId = dailyPickProductId;
        CutoffHour = cutoffHour ?? CutoffHour;
        return Result.Success();
    }
}
