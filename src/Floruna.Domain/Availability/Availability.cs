using Floruna.SharedKernel;

namespace Floruna.Domain.Availability;

/// <summary>O que a receita (ou o item vinculado) exige de um material por unidade do produto.</summary>
/// <param name="QuantityPerUnit">Por unidade do produto, já com a perda esperada.</param>
/// <param name="FlexibleGroup">Linhas do mesmo grupo são alternativas entre si.</param>
public sealed record MaterialRequirement(Guid InventoryItemId, decimal QuantityPerUnit, bool Required, string? FlexibleGroup);

/// <summary>O que o estoque oferece de um material para a data prometida.</summary>
/// <param name="Available">Saldo livre (em estoque menos separado).</param>
/// <param name="Usable">Quanto dos lotes ainda serve na data prometida.</param>
public sealed record MaterialSupply(Guid InventoryItemId, decimal Available, decimal Usable);

public sealed record MaterialShortage(string InventoryItemId, decimal Needed, decimal Have);

public static class AvailabilityReasons
{
    public const string Available = "available";
    public const string NoRequirements = "no_requirements";
    public const string MissingMaterial = "missing_material";
    public const string InsufficientMaterial = "insufficient_material";
    public const string ExpiredLots = "expired_lots";
}

public sealed record AvailabilityResult(bool Available, int MaxQuantity, IReadOnlyList<MaterialShortage> Shortages, IReadOnlyList<string> Reasons);

/// <summary>
/// Avaliador puro de disponibilidade material: quantas unidades dá para produzir, sem tocar no banco e sem reservar nada.
/// Cotação não é reserva: ela informa, e informar errado é prometer flor que não existe.
/// </summary>
public static class AvailabilityEvaluator
{
    public static AvailabilityResult Evaluate(IReadOnlyList<MaterialRequirement> requirements, IReadOnlyList<MaterialSupply> supplies, int quantity)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(supplies);
        if (requirements.Count == 0)
        {
            return new AvailabilityResult(false, 0, [], [AvailabilityReasons.NoRequirements]);
        }

        var supplyByItem = supplies.GroupBy(s => s.InventoryItemId).ToDictionary(g => g.Key, g => g.Last());
        var reasons = new List<string>();
        var shortages = new List<MaterialShortage>();
        var groups = new Dictionary<string, List<MaterialRequirement>>();
        long? maxQuantity = null;

        void Bound(long units) => maxQuantity = maxQuantity is null ? units : Math.Min(maxQuantity.Value, units);
        void Reason(string reason)
        {
            if (!reasons.Contains(reason))
            {
                reasons.Add(reason);
            }
        }

        foreach (var requirement in requirements)
        {
            if (!string.IsNullOrEmpty(requirement.FlexibleGroup))
            {
                if (!groups.TryGetValue(requirement.FlexibleGroup, out var group))
                {
                    groups[requirement.FlexibleGroup] = group = [];
                }

                group.Add(requirement);
                continue;
            }

            if (!requirement.Required)
            {
                continue;
            }

            supplyByItem.TryGetValue(requirement.InventoryItemId, out var supply);
            if (UnitsFromLine(requirement, supply) is { } units)
            {
                Bound(units);
            }

            var needed = requirement.QuantityPerUnit * quantity;
            var have = UsableOf(supply);
            if (have >= needed)
            {
                continue;
            }

            shortages.Add(new MaterialShortage(requirement.InventoryItemId.ToString(), needed, have));
            if (supply is null || supply.Available == 0)
            {
                Reason(AvailabilityReasons.MissingMaterial);
            }
            else if (supply.Usable < supply.Available)
            {
                Reason(AvailabilityReasons.ExpiredLots);
            }
            else
            {
                Reason(AvailabilityReasons.InsufficientMaterial);
            }
        }

        // Grupo flexível: basta UMA alternativa sustentar a quantidade. Qual delas será usada é decisão da substituição.
        foreach (var alternatives in groups.Values)
        {
            long best = 0;
            foreach (var alternative in alternatives)
            {
                supplyByItem.TryGetValue(alternative.InventoryItemId, out var supply);
                best = Math.Max(best, UnitsFromLine(alternative, supply) ?? long.MaxValue);
            }

            Bound(best);
            if (best >= quantity)
            {
                continue;
            }

            var first = alternatives[0];
            supplyByItem.TryGetValue(first.InventoryItemId, out var firstSupply);
            shortages.Add(new MaterialShortage(first.InventoryItemId.ToString(), first.QuantityPerUnit * quantity, UsableOf(firstSupply)));
            Reason(AvailabilityReasons.InsufficientMaterial);
        }

        var bounded = (int)Math.Clamp(maxQuantity ?? 0, 0, int.MaxValue);
        var available = shortages.Count == 0 && bounded >= quantity;
        if (available)
        {
            Reason(AvailabilityReasons.Available);
        }

        return new AvailabilityResult(available, bounded, shortages, reasons);
    }

    /// <summary>O que de fato dá para usar: saldo livre limitado pelos lotes válidos.</summary>
    private static decimal UsableOf(MaterialSupply? supply) => supply is null ? 0 : Math.Max(0, Math.Min(supply.Available, supply.Usable));

    /// <summary>Unidades que uma linha sustenta (arredonda para baixo: meia haste não vira meio buquê); null = sem limite.</summary>
    private static long? UnitsFromLine(MaterialRequirement requirement, MaterialSupply? supply) =>
        requirement.QuantityPerUnit <= 0 ? null : (long)Math.Floor(UsableOf(supply) / requirement.QuantityPerUnit);
}

public static class AvailabilityErrors
{
    public static readonly Error InvalidDate = Error.Validation("VALIDATION_ERROR", "Data inválida: use o formato AAAA-MM-DD.");
    public static readonly Error NoSource = Error.NotFound("NOT_FOUND", "A variação não tem composição publicada nem item de estoque vinculado.");
}

/// <summary>
/// Cotação de disponibilidade: leitura registrada, <b>não reserva</b>. Guarda a versão da receita usada para que uma
/// resposta antiga seja reconhecível como antiga. Vale uma hora.
/// </summary>
public sealed class AvailabilityQuote : AggregateRoot<Guid>, ITenantOwned
{
    /// <summary>Cotação é leitura: vale uma hora e não segura nada.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private AvailabilityQuote()
        : base(Guid.Empty)
    {
        ContractVersion = "availability-quote/v1";
        VariantId = TargetDate = string.Empty;
        Shortages = [];
        Reasons = [];
    }

    private AvailabilityQuote(
        TenantId tenantId, string variantId, int quantity, string targetDate, Guid? compositionVersionId, AvailabilityResult result, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        ContractVersion = "availability-quote/v1";
        VariantId = variantId;
        Quantity = quantity;
        TargetDate = targetDate;
        CompositionVersionId = compositionVersionId;
        Available = result.Available;
        MaxQuantity = result.MaxQuantity;
        Shortages = [.. result.Shortages];
        Reasons = [.. result.Reasons];
        CreatedAt = now;
        UpdatedAt = now;
        ExpiresAt = now + Lifetime;
    }

    public TenantId TenantId { get; private set; }

    public string ContractVersion { get; private set; }

    public string VariantId { get; private set; }

    public int Quantity { get; private set; }

    public string TargetDate { get; private set; }

    /// <summary>Versão da composição avaliada; null em variação simples.</summary>
    public Guid? CompositionVersionId { get; private set; }

    public bool Available { get; private set; }

    public int MaxQuantity { get; private set; }

    public List<MaterialShortage> Shortages { get; private set; }

    public List<string> Reasons { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// Só a recusa vira evento: publicar toda leitura encheria a outbox de ruído e esconderia justamente o caso que
    /// interessa, o pedido que a loja não conseguiu atender.
    /// </summary>
    public static AvailabilityQuote Record(
        TenantId tenantId, string variantId, int quantity, string targetDate, Guid? compositionVersionId, AvailabilityResult result, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(result);
        var quote = new AvailabilityQuote(tenantId, variantId, quantity, targetDate, compositionVersionId, result, now);
        if (!result.Available)
        {
            quote.Raise(new AvailabilityQuoteFailed(
                quote.Id, tenantId, variantId, quantity, targetDate, compositionVersionId, quote.MaxQuantity, quote.Reasons, quote.Shortages, now));
        }

        return quote;
    }
}

public sealed record AvailabilityQuoteFailed(
    Guid QuoteId, TenantId TenantId, string VariantId, int Quantity, string TargetDate, Guid? CompositionVersionId, int MaxQuantity,
    IReadOnlyList<string> Reasons, IReadOnlyList<MaterialShortage> Shortages, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);
