using Floruna.Domain.Compositions;
using Floruna.Domain.Inventory;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class InventoryItemConfiguration : IEntityTypeConfiguration<InventoryItem>
{
    public void Configure(EntityTypeBuilder<InventoryItem> builder)
    {
        builder.ToTable("inventory_items");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Id).ValueGeneratedNever();
        builder.Property(i => i.Code).HasMaxLength(40).IsRequired();
        builder.Property(i => i.Name).HasMaxLength(120).IsRequired();
        builder.Property(i => i.Type).HasMaxLength(20).IsRequired();
        builder.Property(i => i.Unit).HasMaxLength(20).IsRequired();
        builder.HasIndex(i => new { i.TenantId, i.Code }).IsUnique();
        builder.Property(i => i.LotTracked).HasDefaultValue(true);
        builder.HasIndex(i => new { i.TenantId, i.Type, i.IsActive });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(i => i.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class VariantInventoryLinkConfiguration : IEntityTypeConfiguration<VariantInventoryLink>
{
    public void Configure(EntityTypeBuilder<VariantInventoryLink> builder)
    {
        builder.ToTable("variant_inventory_links");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.VariantId).HasMaxLength(28).IsRequired();
        builder.HasIndex(l => new { l.TenantId, l.VariantId }).IsUnique();
        builder.HasIndex(l => new { l.TenantId, l.InventoryItemId, l.IsActive });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(l => l.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<InventoryItem>().WithMany().HasForeignKey(l => l.InventoryItemId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class InventoryLotConfiguration : IEntityTypeConfiguration<InventoryLot>
{
    public void Configure(EntityTypeBuilder<InventoryLot> builder)
    {
        builder.ToTable("inventory_lots", t => t.HasCheckConstraint("ck_inventory_lots_remaining_within_initial", "remaining >= 0 AND remaining <= initial_quantity"));
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.HasIndex(l => new { l.TenantId, l.InventoryItemId });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(l => l.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<InventoryItem>().WithMany().HasForeignKey(l => l.InventoryItemId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CompositionTemplateConfiguration : IEntityTypeConfiguration<CompositionTemplate>
{
    public void Configure(EntityTypeBuilder<CompositionTemplate> builder)
    {
        builder.ToTable("composition_templates");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.VariantId).HasMaxLength(28).IsRequired();
        builder.Property(t => t.Status).HasMaxLength(16).IsRequired();
        builder.HasIndex(t => new { t.TenantId, t.VariantId }).IsUnique();
        builder.HasIndex(t => new { t.TenantId, t.Status, t.UpdatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CompositionVersionConfiguration : IEntityTypeConfiguration<CompositionVersion>
{
    public void Configure(EntityTypeBuilder<CompositionVersion> builder)
    {
        builder.ToTable("composition_versions");
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.Property(v => v.State).HasMaxLength(16).IsRequired();
        builder.OwnsMany(v => v.Lines, line =>
        {
            line.ToJson("lines");
            line.Property(l => l.Unit).HasMaxLength(20);
        });
        builder.HasIndex(v => new { v.TenantId, v.TemplateId, v.Version }).IsUnique();
        builder.HasIndex(v => new { v.TenantId, v.TemplateId, v.State });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(v => v.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CompositionTemplate>().WithMany().HasForeignKey(v => v.TemplateId).OnDelete(DeleteBehavior.Restrict);
    }
}
