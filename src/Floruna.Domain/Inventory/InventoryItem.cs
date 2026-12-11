using Floruna.SharedKernel;

namespace Floruna.Domain.Inventory;

/// <summary>Tipos e unidades do item de inventário (contrato do Nest: <c>inventory-items</c>).</summary>
public static class InventoryItemTypes
{
    public const string Material = "material";
    public const string FinishedGood = "finished_good";

    public static readonly IReadOnlyList<string> Units = ["stem", "unit", "bundle", "meter"];
}

/// <summary>
/// Material (flor, fita, vaso) ou item pronto controlado pelo contexto de inventário. Neste porte só existe o
/// necessário para as composições e a bancada: a API própria de <c>inventory-items</c> ainda não foi portada.
/// </summary>
public sealed class InventoryItem : Entity<Guid>, ITenantOwned
{
    private InventoryItem()
        : base(Guid.Empty)
    {
        Code = Name = Type = Unit = string.Empty;
    }

    private InventoryItem(TenantId tenantId, string code, string name, string type, string unit, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Code = code.Trim().ToUpperInvariant();
        Name = name.Trim();
        Type = type;
        Unit = unit;
        IsActive = true;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    /// <summary>Código operacional único por loja (maiúsculo).</summary>
    public string Code { get; private set; }

    public string Name { get; private set; }

    public string Type { get; private set; }

    public string Unit { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<InventoryItem> Create(TenantId tenantId, string code, string name, string type, string unit, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            return Error.Validation("VALIDATION_ERROR", "Informe código e nome do item.");
        }

        if (type is not (InventoryItemTypes.Material or InventoryItemTypes.FinishedGood) || !InventoryItemTypes.Units.Contains(unit))
        {
            return Error.Validation("VALIDATION_ERROR", "Tipo ou unidade do item inválidos.");
        }

        return new InventoryItem(tenantId, code, name, type, unit, now);
    }

    public void Deactivate(DateTimeOffset now)
    {
        IsActive = false;
        UpdatedAt = now;
    }
}

/// <summary>
/// Lote de um item de inventário (validade e custo por unidade). Material não tem saldo de catálogo: a verdade é o lote.
/// Invariante: 0 ≤ <see cref="Remaining"/> ≤ <see cref="InitialQuantity"/>.
/// </summary>
public sealed class InventoryLot : Entity<Guid>, ITenantOwned, IFefoLot
{
    private InventoryLot()
        : base(Guid.Empty)
    {
    }

    private InventoryLot(TenantId tenantId, Guid inventoryItemId, int quantity, DateTimeOffset? expiresAt, long? unitCostCents, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        InventoryItemId = inventoryItemId;
        InitialQuantity = quantity;
        Remaining = quantity;
        ExpiresAt = expiresAt;
        UnitCostCents = unitCostCents;
        ReceivedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    public int InitialQuantity { get; private set; }

    public int Remaining { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>Centavos por unidade; null = custo desconhecido (conta como zero).</summary>
    public long? UnitCostCents { get; private set; }

    public DateTimeOffset ReceivedAt { get; private set; }

    public static Result<InventoryLot> Receive(TenantId tenantId, Guid inventoryItemId, int quantity, DateTimeOffset? expiresAt, long? unitCostCents, DateTimeOffset now) =>
        quantity < 1 || unitCostCents < 0
            ? Error.Validation("VALIDATION_ERROR", "Quantidade deve ser positiva e o custo não pode ser negativo.")
            : new InventoryLot(tenantId, inventoryItemId, quantity, expiresAt, unitCostCents, now);

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } expires && expires <= now;

    internal void Take(int quantity)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, Remaining);
        Remaining -= quantity;
    }

    /// <summary>Aplica o plano FEFO: baixa cada lote pelo que o plano tirou dele.</summary>
    public static void Apply(IEnumerable<InventoryLot> lots, FefoPlan plan)
    {
        ArgumentNullException.ThrowIfNull(lots);
        ArgumentNullException.ThrowIfNull(plan);
        var byId = lots.ToDictionary(l => l.Id);
        foreach (var allocation in plan.Allocations)
        {
            byId[allocation.LotId].Take(allocation.Quantity);
        }
    }
}
