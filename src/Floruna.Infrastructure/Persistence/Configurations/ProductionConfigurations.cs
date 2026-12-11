using Floruna.Domain.Compositions;
using Floruna.Domain.Inventory;
using Floruna.Domain.Platform;
using Floruna.Domain.Production;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class AssemblyJobConfiguration : IEntityTypeConfiguration<AssemblyJob>
{
    public void Configure(EntityTypeBuilder<AssemblyJob> builder)
    {
        builder.ToTable("assembly_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).ValueGeneratedNever();
        builder.Property(j => j.VariantId).HasMaxLength(28);
        builder.Property(j => j.ProductName).HasMaxLength(200).IsRequired();
        builder.Property(j => j.State).HasMaxLength(16).IsRequired();
        builder.Property(j => j.DueDate).HasMaxLength(10);
        builder.Property(j => j.BlockedReason).HasMaxLength(300).IsRequired();
        builder.OwnsMany(j => j.Lines, line => line.ToJson("lines"));
        builder.HasIndex(j => new { j.TenantId, j.OrderId, j.OrderItemIndex }).IsUnique();
        builder.HasIndex(j => new { j.TenantId, j.State, j.DueDate });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(j => j.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MaterialAllocationConfiguration : IEntityTypeConfiguration<MaterialAllocation>
{
    public void Configure(EntityTypeBuilder<MaterialAllocation> builder)
    {
        builder.ToTable("material_allocations");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Quantity).HasPrecision(18, 3);
        builder.Property(a => a.State).HasMaxLength(16).IsRequired();
        builder.Property(a => a.IdempotencyKey).HasMaxLength(160).IsRequired();
        builder.HasIndex(a => new { a.TenantId, a.IdempotencyKey }).IsUnique();
        builder.HasIndex(a => new { a.TenantId, a.JobId, a.State });
        builder.HasIndex(a => new { a.TenantId, a.InventoryItemId, a.State });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<AssemblyJob>().WithMany().HasForeignKey(a => a.JobId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MaterialConsumptionConfiguration : IEntityTypeConfiguration<MaterialConsumption>
{
    public void Configure(EntityTypeBuilder<MaterialConsumption> builder)
    {
        builder.ToTable("material_consumptions");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.ExpectedQuantity).HasPrecision(18, 3);
        builder.Property(c => c.IdempotencyKey).HasMaxLength(160).IsRequired();
        builder.HasIndex(c => new { c.TenantId, c.IdempotencyKey }).IsUnique();
        builder.HasIndex(c => new { c.TenantId, c.JobId, c.CreatedAt });
        builder.HasIndex(c => new { c.TenantId, c.InventoryItemId, c.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<AssemblyJob>().WithMany().HasForeignKey(c => c.JobId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class WasteRecordConfiguration : IEntityTypeConfiguration<WasteRecord>
{
    public void Configure(EntityTypeBuilder<WasteRecord> builder)
    {
        builder.ToTable("waste_records");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).ValueGeneratedNever();
        builder.Property(w => w.Reason).HasMaxLength(20).IsRequired();
        builder.Property(w => w.ActorId).HasMaxLength(64).IsRequired();
        builder.Property(w => w.Note).HasMaxLength(300).IsRequired();
        builder.Property(w => w.IdempotencyKey).HasMaxLength(160).IsRequired();
        builder.HasIndex(w => new { w.TenantId, w.IdempotencyKey }).IsUnique();
        builder.HasIndex(w => new { w.TenantId, w.Reason, w.CreatedAt });
        builder.HasIndex(w => new { w.TenantId, w.JobId, w.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(w => w.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
