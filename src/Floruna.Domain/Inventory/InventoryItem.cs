using Floruna.SharedKernel;

namespace Floruna.Domain.Inventory;

/// <summary>Tipos e unidades do item de inventário (contrato do Nest: <c>inventory-items</c>).</summary>
public static class InventoryItemTypes
{
    public const string Material = "material";
    public const string FinishedGood = "finished_good";

    public static readonly IReadOnlyList<string> Units = ["stem", "unit", "bundle", "meter"];
}

public static class InventoryItemErrors
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Item de inventário não encontrado.");
    public static readonly Error DuplicateCode = Error.Validation("VALIDATION_ERROR", "Já existe um item de inventário com este código.");
    public static readonly Error ShelfLifeNeedsLots = Error.Validation("VALIDATION_ERROR", "Vida útil padrão exige controle de lote ativo.");
    public static readonly Error DisableLinked = Error.Validation("VALIDATION_ERROR", "Não é possível desativar um item vinculado a variants ativas.");
    public static readonly Error LinkedMustBeFinishedGood = Error.Validation("VALIDATION_ERROR", "Item vinculado a variant deve permanecer como finished_good.");
    public static readonly Error LinkItemDisabled = Error.Validation("VALIDATION_ERROR", "O item de inventário está desativado.");
    public static readonly Error LinkNeedsFinishedGood = Error.Validation("VALIDATION_ERROR", "Somente itens finished_good podem ser vinculados diretamente a variants.");
}

/// <summary>Alteração parcial de um item (PATCH): <c>null</c> = manter. A vida útil tem flag própria porque <c>null</c> também é valor.</summary>
public sealed record InventoryItemPatch(
    string? Code = null, string? Name = null, string? Type = null, string? Unit = null, bool? LotTracked = null,
    bool ShelfLifeProvided = false, int? DefaultShelfLifeDays = null, bool? IsActive = null);

/// <summary>
/// Material (flor, fita, vaso) ou item pronto controlado pelo contexto de inventário (contrato do Nest:
/// <c>inventory-items</c>). Material não tem saldo de catálogo: a verdade são os lotes.
/// </summary>
public sealed class InventoryItem : Entity<Guid>, ITenantOwned
{
    private InventoryItem()
        : base(Guid.Empty)
    {
        Code = Name = Type = Unit = string.Empty;
    }

    private InventoryItem(TenantId tenantId, string code, string name, string type, string unit, bool lotTracked, int? shelfLifeDays, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Code = code.Trim().ToUpperInvariant();
        Name = name.Trim();
        Type = type;
        Unit = unit;
        LotTracked = lotTracked;
        DefaultShelfLifeDays = shelfLifeDays;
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

    /// <summary>Controla validade por lote (padrão do Nest: sim).</summary>
    public bool LotTracked { get; private set; } = true;

    /// <summary>Vida útil padrão em dias; null = sem validade padrão.</summary>
    public int? DefaultShelfLifeDays { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<InventoryItem> Create(
        TenantId tenantId, string code, string name, string type, string unit, DateTimeOffset now,
        bool lotTracked = true, int? defaultShelfLifeDays = null, bool isActive = true)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            return Error.Validation("VALIDATION_ERROR", "Informe código e nome do item.");
        }

        if (type is not (InventoryItemTypes.Material or InventoryItemTypes.FinishedGood) || !InventoryItemTypes.Units.Contains(unit))
        {
            return Error.Validation("VALIDATION_ERROR", "Tipo ou unidade do item inválidos.");
        }

        if (!lotTracked && defaultShelfLifeDays is not null)
        {
            return InventoryItemErrors.ShelfLifeNeedsLots;
        }

        var item = new InventoryItem(tenantId, code, name, type, unit, lotTracked, defaultShelfLifeDays, now);
        if (!isActive)
        {
            item.IsActive = false;
        }

        return item;
    }

    /// <summary>
    /// Aplica o PATCH. Devolve se algo mudou (sem mudança não toca em nada). <paramref name="activeLinks"/> = vínculos
    /// ativos com variações: item vinculado não desativa nem deixa de ser <c>finished_good</c>.
    /// </summary>
    public Result<bool> Update(InventoryItemPatch patch, int activeLinks, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var code = patch.Code is null ? Code : patch.Code.Trim().ToUpperInvariant();
        var name = patch.Name is null ? Name : patch.Name.Trim();
        var type = patch.Type ?? Type;
        var unit = patch.Unit ?? Unit;
        var lotTracked = patch.LotTracked ?? LotTracked;
        var shelfLife = patch.ShelfLifeProvided ? patch.DefaultShelfLifeDays : DefaultShelfLifeDays;
        var isActive = patch.IsActive ?? IsActive;

        if (!lotTracked && shelfLife is not null)
        {
            return InventoryItemErrors.ShelfLifeNeedsLots;
        }

        var changed = code != Code || name != Name || type != Type || unit != Unit || lotTracked != LotTracked
            || shelfLife != DefaultShelfLifeDays || isActive != IsActive;
        if (!changed)
        {
            return false;
        }

        if (activeLinks > 0 && !isActive)
        {
            return InventoryItemErrors.DisableLinked;
        }

        if (activeLinks > 0 && type != InventoryItemTypes.FinishedGood)
        {
            return InventoryItemErrors.LinkedMustBeFinishedGood;
        }

        Code = code;
        Name = name;
        Type = type;
        Unit = unit;
        LotTracked = lotTracked;
        DefaultShelfLifeDays = shelfLife;
        IsActive = isActive;
        UpdatedAt = now;
        return true;
    }

    public void Deactivate(DateTimeOffset now)
    {
        IsActive = false;
        UpdatedAt = now;
    }
}

/// <summary>Vínculo entre a unidade vendável (variação) e o item <c>finished_good</c> que a abastece. Uma linha por variação.</summary>
public sealed class VariantInventoryLink : Entity<Guid>, ITenantOwned
{
    private VariantInventoryLink()
        : base(Guid.Empty)
    {
        VariantId = string.Empty;
    }

    private VariantInventoryLink(TenantId tenantId, Guid productId, string variantId, Guid inventoryItemId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        ProductId = productId;
        VariantId = variantId;
        InventoryItemId = inventoryItemId;
        IsActive = true;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid ProductId { get; private set; }

    public string VariantId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static VariantInventoryLink Create(TenantId tenantId, Guid productId, string variantId, Guid inventoryItemId, DateTimeOffset now) =>
        new(tenantId, productId, variantId, inventoryItemId, now);

    /// <summary>True se o vínculo já valia para este item (nada a fazer).</summary>
    public bool Points(Guid inventoryItemId) => IsActive && InventoryItemId == inventoryItemId;

    public void Relink(Guid productId, Guid inventoryItemId, DateTimeOffset now)
    {
        ProductId = productId;
        InventoryItemId = inventoryItemId;
        IsActive = true;
        UpdatedAt = now;
    }
}

/// <summary>Resumo de saldo de um item, somado dos lotes (a única fonte, D-012).</summary>
public sealed record InventoryItemBalance(int OnHand, int Reserved, DateTimeOffset? LastMovementAt);

public interface IInventoryItemRepository
{
    void Add(InventoryItem item);

    void Add(VariantInventoryLink link);

    Task<InventoryItem?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Item rastreado, para alterar.</summary>
    Task<InventoryItem?> GetTrackedAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> CodeExistsAsync(string code, Guid? excludeId, CancellationToken cancellationToken);

    Task<int> CountActiveLinksAsync(Guid inventoryItemId, CancellationToken cancellationToken);

    Task<VariantInventoryLink?> GetLinkAsync(string variantId, CancellationToken cancellationToken);

    /// <summary>Link rastreado, para alterar.</summary>
    Task<VariantInventoryLink?> GetTrackedLinkAsync(string variantId, CancellationToken cancellationToken);

    /// <summary>Produto dono da variação (id), ou null.</summary>
    Task<Guid?> FindProductOfVariantAsync(string variantId, CancellationToken cancellationToken);

    Task<InventoryItemBalance> BalanceAsync(Guid inventoryItemId, CancellationToken cancellationToken);

    Task<(IReadOnlyList<InventoryItem> Items, int Total)> ListAsync(
        string? search, string? type, string? unit, bool onlyActive, int page, int limit, CancellationToken cancellationToken);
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
