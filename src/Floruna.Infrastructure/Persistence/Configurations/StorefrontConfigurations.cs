using Floruna.Domain.Platform;
using Floruna.Domain.Storefront;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> builder)
    {
        builder.ToTable("campaigns", t => t.HasCheckConstraint("ck_campaigns_window", "ends_at > starts_at"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Name).HasMaxLength(120).IsRequired();
        builder.Property(c => c.Slug).HasMaxLength(60).IsRequired();
        builder.Property(c => c.HeroTitle).HasMaxLength(120).IsRequired();
        builder.Property(c => c.HeroSubtitle).HasMaxLength(200).IsRequired();
        builder.Property(c => c.HeroImage).HasMaxLength(500).IsRequired();
        builder.Property(c => c.CtaLabel).HasMaxLength(60).IsRequired();
        builder.Property(c => c.CtaHref).HasMaxLength(200).IsRequired();
        builder.Property(c => c.AccentColor).HasMaxLength(7).IsRequired();
        builder.Property(c => c.AnnouncementText).HasMaxLength(160).IsRequired();
        builder.Property(c => c.CollectionTitle).HasMaxLength(120).IsRequired();
        builder.Property(c => c.Layout).HasMaxLength(20).IsRequired().HasDefaultValue(CampaignLayouts.Default);
        builder.Ignore(c => c.ProductIds);
        builder.Property<List<Guid>>("_productIds").HasColumnName("product_ids").IsRequired(); // uuid[]: a ordem curada importa
        builder.HasIndex(c => new { c.TenantId, c.Slug }).IsUnique();
        builder.HasIndex(c => new { c.TenantId, c.Published, c.StartsAt, c.EndsAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReviewConfiguration : IEntityTypeConfiguration<Review>
{
    public void Configure(EntityTypeBuilder<Review> builder)
    {
        builder.ToTable("reviews", t => t.HasCheckConstraint("ck_reviews_rating", "rating BETWEEN 1 AND 5"));
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.CustomerName).HasMaxLength(120).IsRequired();
        builder.Property(r => r.CustomerEmail).HasMaxLength(254).IsRequired();
        builder.Property(r => r.Text).HasMaxLength(1_000).IsRequired();
        builder.Property(r => r.PhotoUrl).HasMaxLength(500);
        builder.Property(r => r.Occasion).HasMaxLength(20).IsRequired();
        builder.Property(r => r.AdminReply).HasMaxLength(1_000).IsRequired();
        // Uma avaliação por produto POR PEDIDO (a barreira contra reenviar o mesmo texto). Pedido nulo (legado) não colide.
        builder.HasIndex(r => new { r.TenantId, r.OrderId, r.ProductId }).IsUnique();
        builder.HasIndex(r => new { r.TenantId, r.ProductId, r.IsApproved, r.CreatedAt });
        builder.HasIndex(r => new { r.TenantId, r.IsApproved, r.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ShowcaseItemConfiguration : IEntityTypeConfiguration<ShowcaseItem>
{
    public void Configure(EntityTypeBuilder<ShowcaseItem> builder)
    {
        builder.ToTable("showcase_items");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.StoreName).HasMaxLength(120).IsRequired();
        builder.Property(s => s.ImageUrl).HasMaxLength(500).IsRequired();
        builder.Property(s => s.MobileImageUrl).HasMaxLength(500).IsRequired();
        builder.Property(s => s.Url).HasMaxLength(200).IsRequired();
        builder.HasIndex(s => new { s.Active, s.Order });
    }
}

internal sealed class PickupPointConfiguration : IEntityTypeConfiguration<PickupPoint>
{
    public void Configure(EntityTypeBuilder<PickupPoint> builder)
    {
        builder.ToTable("pickup_points");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Name).HasMaxLength(120).IsRequired();
        builder.Property(p => p.Street).HasMaxLength(200).IsRequired();
        builder.Property(p => p.Number).HasMaxLength(20).IsRequired();
        builder.Property(p => p.Complement).HasMaxLength(120).IsRequired();
        builder.Property(p => p.Neighborhood).HasMaxLength(120).IsRequired();
        builder.Property(p => p.City).HasMaxLength(120).IsRequired();
        builder.Property(p => p.State).HasMaxLength(40).IsRequired();
        builder.Property(p => p.ZipCode).HasMaxLength(9).IsRequired();
        builder.Property(p => p.Hours).HasMaxLength(200).IsRequired();
        builder.HasIndex(p => new { p.TenantId, p.IsActive });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class StorefrontSettingsConfiguration : IEntityTypeConfiguration<StorefrontSettings>
{
    public void Configure(EntityTypeBuilder<StorefrontSettings> builder)
    {
        builder.ToTable("storefront_settings", t => t.HasCheckConstraint("ck_storefront_settings_cutoff", "cutoff_hour BETWEEN 0 AND 23"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.HasIndex(s => s.TenantId).IsUnique(); // uma linha por loja
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
