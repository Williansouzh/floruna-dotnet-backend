using Floruna.Domain.Platform;
using Floruna.Domain.Shipping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class ShippingSettingsConfiguration : IEntityTypeConfiguration<ShippingSettings>
{
    public void Configure(EntityTypeBuilder<ShippingSettings> builder)
    {
        builder.ToTable("shipping_settings", t =>
        {
            t.HasCheckConstraint("ck_shipping_settings_production_days", "extra_production_days BETWEEN 0 AND 30");
            t.HasCheckConstraint("ck_shipping_settings_fallback_mode", "fallback_mode IN ('flat_rate', 'message')");
            t.HasCheckConstraint("ck_shipping_settings_local_zone_priority", "local_zone_priority IN ('both', 'local_only')");
        });
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.OriginZip).HasMaxLength(8).IsRequired();
        builder.Property(s => s.SenderName).HasMaxLength(120).IsRequired();
        builder.Property(s => s.SenderEmail).HasMaxLength(160).IsRequired();
        builder.Property(s => s.SenderPhone).HasMaxLength(13).IsRequired();
        builder.Property(s => s.SenderDocument).HasMaxLength(14).IsRequired();
        builder.Property(s => s.Street).HasMaxLength(200).IsRequired();
        builder.Property(s => s.Number).HasMaxLength(30).IsRequired();
        builder.Property(s => s.Complement).HasMaxLength(120).IsRequired();
        builder.Property(s => s.Neighborhood).HasMaxLength(120).IsRequired();
        builder.Property(s => s.City).HasMaxLength(120).IsRequired();
        builder.Property(s => s.State).HasMaxLength(2).IsRequired();
        builder.ComplexProperty(s => s.DefaultPackage, package =>
        {
            package.Property(x => x.WeightGrams).HasColumnName("default_weight_grams");
            package.Property(x => x.HeightCm).HasColumnName("default_height_cm");
            package.Property(x => x.WidthCm).HasColumnName("default_width_cm");
            package.Property(x => x.LengthCm).HasColumnName("default_length_cm");
        });
        builder.Property(s => s.EnabledServices).IsRequired(); // text[] no PostgreSQL
        builder.Property(s => s.FallbackMode).HasMaxLength(16).IsRequired();
        builder.Property(s => s.FallbackMessage).HasMaxLength(280).IsRequired();
        builder.Property(s => s.LocalZonePriority).HasMaxLength(16).IsRequired();
        builder.HasIndex(s => s.TenantId).IsUnique();
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ShippingConnectionConfiguration : IEntityTypeConfiguration<ShippingConnection>
{
    public void Configure(EntityTypeBuilder<ShippingConnection> builder)
    {
        builder.ToTable("shipping_connections", t => t.HasCheckConstraint("ck_shipping_connections_status", "status IN ('connected', 'needs_reauth')"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Environment).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        // Tokens cifrados (JWT cifrado passa de 1 KB): texto livre, nunca devolvido pela API.
        builder.Property(c => c.AccessTokenEncrypted).HasColumnType("text").IsRequired();
        builder.Property(c => c.RefreshTokenEncrypted).HasColumnType("text").IsRequired();
        builder.Ignore(c => c.IsUsable);
        builder.HasIndex(c => c.TenantId).IsUnique();
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
