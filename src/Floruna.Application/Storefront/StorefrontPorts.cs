using Floruna.Application.Catalog;
using Floruna.Domain.Storefront;

namespace Floruna.Application.Storefront;

public sealed record OccasionFacet(string Occasion, int Count);

public sealed record StorefrontCounts(int DeliveredOrders, int CustomersServed, int ActiveProducts, int RatingCount, decimal RatingAverage);

public sealed record CustomerProfile(Guid Id, string Name, string Email, string Phone, DateTimeOffset CreatedAt);

/// <summary>
/// Persistência da vitrine (campanhas, avaliações, vitrines de exemplo, pontos de retirada e o arranjo do dia).
/// Leituras de lista são sem rastreamento; os <c>Get*</c> devolvem a entidade rastreada para o handler alterar.
/// </summary>
public interface IStorefrontStore
{
    void Add(Campaign campaign);

    void Remove(Campaign campaign);

    Task<Campaign?> GetCampaignAsync(Guid id, CancellationToken cancellationToken);

    Task<Campaign?> GetCampaignBySlugAsync(string slug, CancellationToken cancellationToken);

    Task<bool> CampaignSlugTakenAsync(string slug, Guid? exceptId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Campaign>> ListCampaignsAsync(CancellationToken cancellationToken);

    /// <summary>Publicadas cuja janela contém <paramref name="now"/>, a que termina antes primeiro.</summary>
    Task<IReadOnlyList<Campaign>> ActiveCampaignCandidatesAsync(DateTimeOffset now, CancellationToken cancellationToken);

    void Add(Review review);

    void Remove(Review review);

    Task<Review?> GetReviewAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> ReviewExistsAsync(Guid orderId, Guid productId, CancellationToken cancellationToken);

    Task<(IReadOnlyList<Review> Items, int Total)> ApprovedReviewsAsync(Guid productId, string? occasion, int page, int limit, CancellationToken cancellationToken);

    Task<(int Count, decimal Average)> ProductStatsAsync(Guid productId, CancellationToken cancellationToken);

    Task<IReadOnlyList<OccasionFacet>> OccasionFacetsAsync(Guid productId, CancellationToken cancellationToken);

    Task<(IReadOnlyList<Review> Items, int Total)> ModerationListAsync(bool approved, int page, int limit, CancellationToken cancellationToken);

    /// <summary>Maior nota entre as aprovadas com texto; a mais recente desempata.</summary>
    Task<Review?> FeaturedReviewAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> ReviewedProductIdsAsync(Guid orderId, CancellationToken cancellationToken);

    void Add(ShowcaseItem item);

    void Remove(ShowcaseItem item);

    Task<ShowcaseItem?> GetShowcaseAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<ShowcaseItem>> ListShowcaseAsync(bool onlyActive, CancellationToken cancellationToken);

    void Add(PickupPoint point);

    void Remove(PickupPoint point);

    Task<PickupPoint?> GetPickupPointAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<PickupPoint>> ListPickupPointsAsync(bool onlyActive, CancellationToken cancellationToken);

    void Add(StorefrontSettings settings);

    Task<StorefrontSettings?> GetSettingsAsync(CancellationToken cancellationToken);

    Task<StorefrontCounts> CountsAsync(CancellationToken cancellationToken);

    Task<CustomerProfile?> GetCustomerAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Resposta de produto da vitrine: o catálogo sem custo, na ordem pedida, só ativos.</summary>
internal static class StorefrontProducts
{
    public static async Task<IReadOnlyList<ProductResponse>> ActiveInOrderAsync(ICatalogQueries catalog, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0 ? [] : await catalog.GetProductsInOrderAsync(ids, true, cancellationToken);
}
