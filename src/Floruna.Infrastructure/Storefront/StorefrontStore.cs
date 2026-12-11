using Floruna.Application.Storefront;
using Floruna.Domain.Ordering;
using Floruna.Domain.Storefront;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Floruna.Infrastructure.Storefront;

internal sealed class StorefrontStore(FlorunaDbContext db) : IStorefrontStore
{
    public void Add(Campaign campaign) => db.Campaigns.Add(campaign);

    public void Remove(Campaign campaign) => db.Campaigns.Remove(campaign);

    public Task<Campaign?> GetCampaignAsync(Guid id, CancellationToken cancellationToken) =>
        db.Campaigns.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<Campaign?> GetCampaignBySlugAsync(string slug, CancellationToken cancellationToken) =>
        db.Campaigns.AsNoTracking().FirstOrDefaultAsync(c => c.Slug == slug, cancellationToken);

    public Task<bool> CampaignSlugTakenAsync(string slug, Guid? exceptId, CancellationToken cancellationToken) =>
        db.Campaigns.AnyAsync(c => c.Slug == slug && c.Id != exceptId, cancellationToken);

    public async Task<IReadOnlyList<Campaign>> ListCampaignsAsync(CancellationToken cancellationToken) =>
        await db.Campaigns.AsNoTracking().OrderByDescending(c => c.StartsAt).ThenByDescending(c => c.Id).Take(500).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Campaign>> ActiveCampaignCandidatesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Campaigns.AsNoTracking().Where(c => c.Published && c.StartsAt <= now && c.EndsAt >= now).OrderBy(c => c.EndsAt).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

    public void Add(Review review) => db.Reviews.Add(review);

    public void Remove(Review review) => db.Reviews.Remove(review);

    public Task<Review?> GetReviewAsync(Guid id, CancellationToken cancellationToken) => db.Reviews.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<bool> ReviewExistsAsync(Guid orderId, Guid productId, CancellationToken cancellationToken) =>
        db.Reviews.AnyAsync(r => r.OrderId == orderId && r.ProductId == productId, cancellationToken);

    public async Task<(IReadOnlyList<Review> Items, int Total)> ApprovedReviewsAsync(Guid productId, string? occasion, int page, int limit, CancellationToken cancellationToken)
    {
        var query = db.Reviews.AsNoTracking().Where(r => r.ProductId == productId && r.IsApproved && (occasion == null || r.Occasion == occasion));
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(r => r.IsPinned).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return (items, total);
    }

    public async Task<(int Count, decimal Average)> ProductStatsAsync(Guid productId, CancellationToken cancellationToken) =>
        await StatsAsync(db.Reviews.Where(r => r.ProductId == productId && r.IsApproved), cancellationToken);

    public async Task<IReadOnlyList<OccasionFacet>> OccasionFacetsAsync(Guid productId, CancellationToken cancellationToken)
    {
        var rows = await db.Reviews.AsNoTracking().Where(r => r.ProductId == productId && r.IsApproved && r.Occasion != string.Empty)
            .GroupBy(r => r.Occasion).Select(g => new { Occasion = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        return [.. rows.OrderByDescending(f => f.Count).ThenBy(f => f.Occasion, StringComparer.Ordinal).Select(f => new OccasionFacet(f.Occasion, f.Count))];
    }

    public async Task<(IReadOnlyList<Review> Items, int Total)> ModerationListAsync(bool approved, int page, int limit, CancellationToken cancellationToken)
    {
        var query = db.Reviews.AsNoTracking().Where(r => r.IsApproved == approved);
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip((page - 1) * limit).Take(limit).ToListAsync(cancellationToken);
        return (items, total);
    }

    public Task<Review?> FeaturedReviewAsync(CancellationToken cancellationToken) =>
        db.Reviews.AsNoTracking().Where(r => r.IsApproved && r.Text != string.Empty)
            .OrderByDescending(r => r.Rating).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> ReviewedProductIdsAsync(Guid orderId, CancellationToken cancellationToken) =>
        await db.Reviews.AsNoTracking().Where(r => r.OrderId == orderId).Select(r => r.ProductId).ToListAsync(cancellationToken);

    public void Add(ShowcaseItem item) => db.ShowcaseItems.Add(item);

    public void Remove(ShowcaseItem item) => db.ShowcaseItems.Remove(item);

    public Task<ShowcaseItem?> GetShowcaseAsync(Guid id, CancellationToken cancellationToken) => db.ShowcaseItems.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ShowcaseItem>> ListShowcaseAsync(bool onlyActive, CancellationToken cancellationToken) =>
        await db.ShowcaseItems.AsNoTracking().Where(s => !onlyActive || s.Active).OrderBy(s => s.Order).ThenBy(s => s.CreatedAt).Take(500).ToListAsync(cancellationToken);

    public void Add(PickupPoint point) => db.PickupPoints.Add(point);

    public void Remove(PickupPoint point) => db.PickupPoints.Remove(point);

    public Task<PickupPoint?> GetPickupPointAsync(Guid id, CancellationToken cancellationToken) => db.PickupPoints.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public async Task<IReadOnlyList<PickupPoint>> ListPickupPointsAsync(bool onlyActive, CancellationToken cancellationToken) =>
        await db.PickupPoints.AsNoTracking().Where(p => !onlyActive || p.IsActive).OrderBy(p => p.Name).ThenBy(p => p.Id).Take(500).ToListAsync(cancellationToken);

    public void Add(StorefrontSettings settings) => db.StorefrontSettings.Add(settings);

    public Task<StorefrontSettings?> GetSettingsAsync(CancellationToken cancellationToken) => db.StorefrontSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task<StorefrontCounts> CountsAsync(CancellationToken cancellationToken)
    {
        var delivered = db.Orders.Where(o => o.Status == OrderStatus.Entregue);
        var orders = await delivered.CountAsync(cancellationToken);
        var customers = await delivered.Select(o => o.Customer.Phone).Distinct().CountAsync(cancellationToken);
        var products = await db.Products.CountAsync(p => p.IsActive, cancellationToken);
        var (ratingCount, ratingAverage) = await StatsAsync(db.Reviews.Where(r => r.IsApproved), cancellationToken);
        return new StorefrontCounts(orders, customers, products, ratingCount, ratingAverage);
    }

    public async Task<CustomerProfile?> GetCustomerAsync(Guid id, CancellationToken cancellationToken)
    {
        var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == new Domain.Customers.CustomerId(id), cancellationToken);
        return customer is null ? null : new CustomerProfile(customer.Id.Value, customer.Name, customer.Email.Value, customer.Phone, customer.CreatedAt);
    }

    /// <summary>Média com 1 casa (como o Nest). Contagem e soma saem de UMA consulta.</summary>
    private static async Task<(int Count, decimal Average)> StatsAsync(IQueryable<Review> reviews, CancellationToken cancellationToken)
    {
        var row = await reviews.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Sum = g.Sum(r => (long)r.Rating) }).FirstOrDefaultAsync(cancellationToken);
        return row is null ? (0, 0) : (row.Count, ReviewStats.Average(row.Sum, row.Count));
    }
}
