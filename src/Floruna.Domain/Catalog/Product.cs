using Floruna.Domain.Integrations;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Domain.Catalog;

/// <summary>Categoria fixa legada do Nest (ainda obrigatória no contrato; as dinâmicas ficam em <see cref="Category"/>).</summary>
public enum ProductCategory
{
    Romance,
    Buques,
    Eventos,
    Presentes,
    Cartoes,
}

/// <summary>Dados de entrada de um produto (o que o lojista preenche no formulário).</summary>
public sealed record ProductDraft(
    string Name,
    string? Slug,
    string ShortDescription,
    string Description,
    ProductCategory Category,
    IReadOnlyList<CategoryId> CategoryIds,
    long PriceCents,
    long? DiscountPriceCents,
    long? CostCents,
    IReadOnlyList<string> Images,
    int LowStockThreshold,
    bool IsActive,
    bool IsFeatured,
    string? Sku,
    string? Barcode,
    IReadOnlyList<VariantDraft> Variants,
    IReadOnlyList<ProductVideo>? Videos = null,
    ProductFiscal? Fiscal = null,
    ShippingPackage? Package = null);

/// <summary>
/// Classificação tributária do produto, conferida pelo contador da loja (contrato do Nest: <c>ncm</c>, <c>cest</c>,
/// <c>origem</c>, <c>cfop</c>, <c>csosn</c>, <c>cst</c>, <c>unidade</c>). Vazio = não informado.
/// </summary>
public sealed record ProductFiscal(string Ncm, string Cest, string Origem, string Cfop, string Csosn, string Cst, string Unidade)
{
    public static readonly ProductFiscal Empty = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "UN");

    /// <summary>Como no Nest: NCM, CFOP, origem e unidade, e ao menos um de CSOSN (Simples) ou CST.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Ncm) && !string.IsNullOrWhiteSpace(Cfop) && !string.IsNullOrWhiteSpace(Origem) && !string.IsNullOrWhiteSpace(Unidade)
        && (!string.IsNullOrWhiteSpace(Csosn) || !string.IsNullOrWhiteSpace(Cst));

    public ProductFiscal Normalized() => new(Ncm.Trim(), Cest.Trim(), Origem.Trim(), Cfop.Trim(), Csosn.Trim(), Cst.Trim(), Unidade.Trim());
}

/// <param name="Id">Ausente = variação nova (ou casamento pelo nome com uma existente).</param>
/// <param name="PriceCents">Preço FINAL da variação.</param>
public sealed record VariantDraft(string? Id, string? Sku, string Label, long PriceCents, bool? IsActive);

/// <summary>Unidade comprável de um produto (tamanho, cor). Entidade dentro do agregado Product.</summary>
public sealed class ProductVariant
{
    private ProductVariant()
    {
        Id = default;
        Label = string.Empty;
    }

    internal ProductVariant(VariantId id, string? sku, string label, Money price, bool isActive, string productionPolicy = ProductionPolicies.FinishedGood)
    {
        Id = id;
        ProductionPolicy = productionPolicy;
        Sku = sku;
        Label = label;
        PriceCents = price.Cents;
        IsActive = isActive;
    }

    public VariantId Id { get; private set; }

    public string? Sku { get; private set; }

    public string Label { get; private set; }

    /// <summary>Persistido em centavos (coluna numérica filtrável no SQL); <see cref="Price"/> é a visão de domínio.</summary>
    public long PriceCents { get; private set; }

    public Money Price => Money.FromCents(PriceCents);

    public bool IsActive { get; private set; }

    /// <summary>Como a unidade é obtida: estocada pronta (<c>finished_good</c>) ou montada por receita (<c>composition</c>).</summary>
    public string ProductionPolicy { get; private set; } = ProductionPolicies.FinishedGood;

    internal void SetProductionPolicy(string policy) => ProductionPolicy = policy;
}

/// <summary>Políticas de produção da variação (contrato do Nest).</summary>
public static class ProductionPolicies
{
    public const string FinishedGood = "finished_good";
    public const string Composition = "composition";
}

public sealed class ProductCategoryLink
{
    private ProductCategoryLink()
    {
    }

    internal ProductCategoryLink(CategoryId categoryId) => CategoryId = categoryId;

    public CategoryId CategoryId { get; private set; }
}

/// <summary>
/// Produto do catálogo. Raiz de agregado: as variações só mudam por aqui,
/// então as regras entre elas (nomes/SKUs únicos, IDs estáveis) ficam num lugar só.
/// </summary>
/// <remarks>
/// O produto NÃO guarda estoque: a disponibilidade vem do agregado
/// <c>Inventory.StockItem</c> (lotes + ledger). Uma fonte da verdade só (D-012).
/// </remarks>
public sealed class Product : AggregateRoot<ProductId>, ITenantOwned
{
    public const int MaxVariants = 12;
    public const int MaxCategories = 8;

    private readonly List<ProductVariant> _variants = [];
    private readonly List<ProductCategoryLink> _categories = [];

    private Product()
        : base(default)
    {
        Name = string.Empty;
        Slug = null!;
        ShortDescription = string.Empty;
        Description = string.Empty;
        Images = [];
        Videos = [];
        Sku = string.Empty;
        Barcode = string.Empty;
    }

    private Product(ProductId id, TenantId tenantId, DateTimeOffset now)
        : base(id)
    {
        Name = string.Empty;
        Slug = null!;
        ShortDescription = string.Empty;
        Description = string.Empty;
        Images = [];
        Videos = [];
        Sku = string.Empty;
        Barcode = string.Empty;
        TenantId = tenantId;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Sku { get; private set; }

    public string Barcode { get; private set; }

    /// <summary>Tributação do produto; usada na emissão de NFC-e/NF-e.</summary>
    public ProductFiscal Fiscal { get; private set; } = ProductFiscal.Empty;

    /// <summary>Peso e medidas para cotar o frete. Vazio = usa a embalagem padrão da loja.</summary>
    public ShippingPackage Package { get; private set; } = ShippingPackage.Empty;

    public CatalogSlug Slug { get; private set; }

    public string Name { get; private set; }

    public string ShortDescription { get; private set; }

    public string Description { get; private set; }

    public ProductCategory Category { get; private set; }

    // Dinheiro persistido em centavos: colunas numéricas que o SQL consegue filtrar
    // e ordenar ("preço efetivo entre X e Y"). As propriedades Money são a visão de domínio.
    public long PriceCents { get; private set; }

    public long? DiscountPriceCents { get; private set; }

    /// <summary>Custo corrente (margem). Nunca exposto na vitrine.</summary>
    public long? CostCents { get; private set; }

    public Money Price => Money.FromCents(PriceCents);

    public Money? DiscountPrice => DiscountPriceCents is { } d ? Money.FromCents(d) : null;

    public Money? Cost => CostCents is { } c ? Money.FromCents(c) : null;

    public List<string> Images { get; private set; }

    /// <summary>Vídeos curtos (opcional, até <see cref="ProductVideo.MaxPerProduct"/>). Em jsonb.</summary>
    public List<ProductVideo> Videos { get; private set; }

    public int LowStockThreshold { get; private set; }

    public bool IsActive { get; private set; }

    public bool IsFeatured { get; private set; }

    public IReadOnlyList<ProductVariant> Variants => _variants.AsReadOnly();

    public IReadOnlyList<ProductCategoryLink> Categories => _categories.AsReadOnly();

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>O que o cliente paga hoje: o promocional, se houver.</summary>
    public Money EffectivePrice => DiscountPrice ?? Price;

    public static Result<Product> Create(TenantId tenantId, ProductDraft draft, DateTimeOffset now)
    {
        var product = new Product(ProductId.New(), tenantId, now);
        var applied = product.Apply(draft, now);
        return applied.IsSuccess ? product : applied.Error;
    }

    public Result Update(ProductDraft draft, DateTimeOffset now) => Apply(draft, now);

    /// <summary>Reposição com custo informado atualiza o custo corrente (RN-25).</summary>
    public void UpdateCost(long costCents, DateTimeOffset now)
    {
        CostCents = Money.FromCents(costCents).Cents;
        UpdatedAt = now;
    }

    /// <summary>Publicar uma composição liga a variação à receita; arquivar devolve ao produto pronto.</summary>
    public Result SetVariantProductionPolicy(string variantId, string policy, DateTimeOffset now)
    {
        var variant = _variants.Find(v => v.Id.Value == variantId);
        if (variant is null)
        {
            return CatalogErrors.VariantNotFound;
        }

        variant.SetProductionPolicy(policy);
        UpdatedAt = now;
        return Result.Success();
    }

    private Result Apply(ProductDraft draft, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var slug = CatalogSlug.FromInputOrName(draft.Slug, draft.Name);
        if (slug.IsFailure)
        {
            return slug.Error;
        }

        if (draft.DiscountPriceCents is { } discount && discount >= draft.PriceCents)
        {
            return CatalogErrors.DiscountNotBelowPrice; // RN-11
        }

        if (draft.Images.Count == 0)
        {
            return CatalogErrors.ImagesRequired;
        }

        // Rascunho (inativo) pode ficar sem preço — a loja põe o preço e publica. Ativo exige preço.
        if (draft.IsActive && draft.PriceCents < 1)
        {
            return CatalogErrors.PriceRequiredToActivate;
        }

        if (draft.Videos is { } incomingVideos)
        {
            if (incomingVideos.Count > ProductVideo.MaxPerProduct)
            {
                return CatalogErrors.TooManyVideos;
            }

            if (incomingVideos.Any(v => string.IsNullOrWhiteSpace(v.Url) || string.IsNullOrWhiteSpace(v.PosterUrl)
                || v.DurationMs < ProductVideo.MinDurationMs || v.DurationMs > ProductVideo.MaxDurationMs))
            {
                return CatalogErrors.InvalidVideo;
            }
        }

        if (draft.CategoryIds.Distinct().Count() != draft.CategoryIds.Count)
        {
            return CatalogErrors.DuplicateCategories;
        }

        if (draft.Package is { } package && package.Validate() is { IsFailure: true } invalidPackage)
        {
            return invalidPackage.Error;
        }

        var variants = ReconcileVariants(draft.Variants);
        if (variants.IsFailure)
        {
            return variants.Error;
        }

        Name = draft.Name.Trim();
        Slug = slug.Value;
        ShortDescription = draft.ShortDescription.Trim();
        Description = draft.Description.Trim();
        Category = draft.Category;
        PriceCents = Money.FromCents(draft.PriceCents).Cents;
        DiscountPriceCents = draft.DiscountPriceCents is { } d ? Money.FromCents(d).Cents : null;
        CostCents = draft.CostCents is { } c ? Money.FromCents(c).Cents : null;
        Images = [.. draft.Images];
        if (draft.Videos is not null)
        {
            Videos = [.. draft.Videos];
        }

        LowStockThreshold = draft.LowStockThreshold;
        IsActive = draft.IsActive;
        IsFeatured = draft.IsFeatured;
        Sku = draft.Sku?.Trim().ToUpperInvariant() ?? string.Empty;
        Barcode = draft.Barcode?.Trim() ?? string.Empty;
        if (draft.Fiscal is { } fiscal)
        {
            Fiscal = fiscal.Normalized();
        }

        if (draft.Package is { } newPackage)
        {
            Package = newPackage;
        }

        _categories.Clear();
        _categories.AddRange(draft.CategoryIds.Select(id => new ProductCategoryLink(id)));
        AnnounceVariantChanges(_variants, variants.Value, now);
        _variants.Clear();
        _variants.AddRange(variants.Value);
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// Casa as variações recebidas com as atuais para PRESERVAR os IDs (mesma lógica
    /// do <c>prepareVariants</c> do Nest): pelo ID, ou pelo nome quando o ID não vem.
    /// Uma variação "M" renomeada para "Médio" mantém o mesmo ID se o ID for enviado.
    /// </summary>
    /// <summary>
    /// Produto apagado: cada variação publica <c>catalog.variant.disabled</c> e cada coleção que o continha,
    /// <c>catalog.collection.membership-changed</c> com <c>removedProductId</c> (como no Nest).
    /// </summary>
    public void AnnounceDeleted(IReadOnlyCollection<CollectionId> collections, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(collections);
        foreach (var variant in _variants)
        {
            Raise(VariantEvent("catalog.variant.disabled", variant, isActive: false, ["isActive"], now));
        }

        foreach (var collection in collections)
        {
            Raise(new IntegrationEvent("catalog.collection.membership-changed", TenantId, collection.ToString(), new Dictionary<string, object?>
            {
                ["collectionId"] = collection.ToString(),
                ["removedProductId"] = Id.ToString(),
            }, now));
        }
    }

    /// <summary>Contrato do Nest: variação nova = <c>created</c>; desativada ou removida = <c>disabled</c>; outra mudança = <c>updated</c>.</summary>
    private void AnnounceVariantChanges(IReadOnlyList<ProductVariant> before, IReadOnlyList<ProductVariant> after, DateTimeOffset now)
    {
        var previous = before.ToDictionary(v => v.Id.Value, StringComparer.Ordinal);
        foreach (var variant in after)
        {
            if (!previous.Remove(variant.Id.Value, out var old))
            {
                Raise(VariantEvent("catalog.variant.created", variant, variant.IsActive, null, now));
                continue;
            }

            var changed = new List<string>();
            if (old.Sku != variant.Sku)
            {
                changed.Add("sku");
            }

            if (old.Label != variant.Label)
            {
                changed.Add("label");
            }

            if (old.PriceCents != variant.PriceCents)
            {
                changed.Add("price");
            }

            if (old.IsActive != variant.IsActive)
            {
                changed.Add("isActive");
            }

            if (changed.Count > 0)
            {
                var type = old.IsActive && !variant.IsActive ? "catalog.variant.disabled" : "catalog.variant.updated";
                Raise(VariantEvent(type, variant, variant.IsActive, changed, now));
            }
        }

        foreach (var removed in previous.Values)
        {
            Raise(VariantEvent("catalog.variant.disabled", removed, isActive: false, ["isActive"], now));
        }
    }

    private IntegrationEvent VariantEvent(string type, ProductVariant variant, bool isActive, IReadOnlyList<string>? changedFields, DateTimeOffset now)
    {
        var data = new Dictionary<string, object?>
        {
            ["productId"] = Id.ToString(),
            ["variantId"] = variant.Id.Value,
            ["sku"] = variant.Sku,
            ["label"] = variant.Label,
            ["price"] = variant.PriceCents,
            ["isActive"] = isActive,
            ["inventoryPolicy"] = "shared_product",
            ["productionPolicy"] = variant.ProductionPolicy,
        };
        if (changedFields is not null)
        {
            data["changedFields"] = changedFields;
        }

        return new IntegrationEvent(type, TenantId, Id.ToString(), data, now);
    }

    private Result<List<ProductVariant>> ReconcileVariants(IReadOnlyList<VariantDraft> incoming)
    {
        if (incoming.Count > MaxVariants)
        {
            return CatalogErrors.TooManyVariants;
        }

        var byId = _variants.ToDictionary(v => v.Id.Value, StringComparer.Ordinal);
        var byLabel = _variants.GroupBy(v => v.Label.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ProductVariant>(incoming.Count);

        foreach (var input in incoming)
        {
            ProductVariant? existing = null;
            if (input.Id is not null)
            {
                if (!VariantId.IsValid(input.Id))
                {
                    return Error.Validation("VALIDATION_ERROR", "ID de variação inválido.", ["ID de variação inválido."]);
                }

                if (_variants.Count > 0 && !byId.TryGetValue(input.Id, out existing))
                {
                    return CatalogErrors.VariantNotInProduct(input.Label);
                }
            }
            else if (byLabel.TryGetValue(input.Label.Trim().ToLowerInvariant(), out var match) && !claimed.Contains(match.Id.Value))
            {
                existing = match;
            }

            var id = existing?.Id ?? (input.Id is not null ? new VariantId(input.Id) : VariantId.New());
            claimed.Add(id.Value);
            var sku = (input.Sku ?? existing?.Sku)?.Trim().ToUpperInvariant();
            result.Add(new ProductVariant(
                id,
                string.IsNullOrEmpty(sku) ? null : sku,
                input.Label.Trim(),
                Money.FromCents(input.PriceCents),
                input.IsActive ?? existing?.IsActive ?? true,
                existing?.ProductionPolicy ?? ProductionPolicies.FinishedGood));
        }

        if (result.Select(v => v.Label.ToLowerInvariant()).Distinct().Count() != result.Count)
        {
            return CatalogErrors.DuplicateVariantLabel;
        }

        if (result.Select(v => v.Id).Distinct().Count() != result.Count)
        {
            return CatalogErrors.DuplicateVariantId;
        }

        var skus = result.Where(v => v.Sku is not null).Select(v => v.Sku).ToList();
        return skus.Distinct(StringComparer.Ordinal).Count() != skus.Count ? CatalogErrors.DuplicateVariantSku : result;
    }
}
