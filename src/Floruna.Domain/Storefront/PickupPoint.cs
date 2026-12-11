using Floruna.SharedKernel;

namespace Floruna.Domain.Storefront;

public sealed record PickupPointSpec(
    string Name, string Street, string Number, string Complement, string Neighborhood, string City, string State, string ZipCode,
    string Hours, bool IsActive);

/// <summary>Ponto de retirada configurável pelo painel (contrato do Nest: <c>pickup-points</c>).</summary>
public sealed class PickupPoint : Entity<Guid>, ITenantOwned
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Ponto de retirada não encontrado.");

    private PickupPoint()
        : base(Guid.Empty)
    {
        Name = Street = Number = Complement = Neighborhood = City = State = ZipCode = Hours = string.Empty;
    }

    public PickupPoint(TenantId tenantId, PickupPointSpec spec, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Name = Street = Number = Complement = Neighborhood = City = State = ZipCode = Hours = string.Empty;
        CreatedAt = now;
        Update(spec, now);
    }

    public TenantId TenantId { get; private set; }

    public string Name { get; private set; }

    public string Street { get; private set; }

    public string Number { get; private set; }

    public string Complement { get; private set; }

    public string Neighborhood { get; private set; }

    public string City { get; private set; }

    public string State { get; private set; }

    public string ZipCode { get; private set; }

    /// <summary>Texto livre (ex.: "Seg–Sex 9h–18h").</summary>
    public string Hours { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Update(PickupPointSpec spec, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spec);
        (Name, Street, Number, Complement) = (spec.Name.Trim(), spec.Street.Trim(), spec.Number.Trim(), spec.Complement);
        (Neighborhood, City, State, ZipCode, Hours, IsActive) = (spec.Neighborhood.Trim(), spec.City.Trim(), spec.State.Trim(), spec.ZipCode.Trim(), spec.Hours, spec.IsActive);
        UpdatedAt = now;
    }
}
