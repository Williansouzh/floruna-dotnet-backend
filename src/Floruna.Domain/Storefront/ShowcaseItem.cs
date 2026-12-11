using Floruna.SharedKernel;

namespace Floruna.Domain.Storefront;

/// <summary>
/// Vitrine de exemplo da landing da PLATAFORMA. Recurso GLOBAL: não é <see cref="ITenantOwned"/>
/// (o superadmin escolhe quais lojas aparecem no carrossel).
/// </summary>
public sealed class ShowcaseItem : Entity<Guid>
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Vitrine não encontrada.");

    private ShowcaseItem()
        : base(Guid.Empty)
    {
        StoreName = ImageUrl = MobileImageUrl = Url = string.Empty;
    }

    public ShowcaseItem(string storeName, string imageUrl, string mobileImageUrl, string url, int order, bool active, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        (StoreName, ImageUrl, MobileImageUrl, Url, Order, Active) = (storeName.Trim(), imageUrl, mobileImageUrl, url, order, active);
        CreatedAt = UpdatedAt = now;
    }

    public string StoreName { get; private set; }

    public string ImageUrl { get; private set; }

    public string MobileImageUrl { get; private set; }

    public string Url { get; private set; }

    public int Order { get; private set; }

    public bool Active { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Update(string storeName, string imageUrl, string mobileImageUrl, string url, int order, bool active, DateTimeOffset now)
    {
        (StoreName, ImageUrl, MobileImageUrl, Url, Order, Active) = (storeName.Trim(), imageUrl, mobileImageUrl, url, order, active);
        UpdatedAt = now;
    }
}
