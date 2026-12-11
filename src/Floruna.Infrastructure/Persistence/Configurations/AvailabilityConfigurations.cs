using Floruna.Domain.Availability;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class AvailabilityQuoteConfiguration : IEntityTypeConfiguration<AvailabilityQuote>
{
    public void Configure(EntityTypeBuilder<AvailabilityQuote> builder)
    {
        builder.ToTable("availability_quotes");
        builder.HasKey(q => q.Id);
        builder.Property(q => q.Id).ValueGeneratedNever();
        builder.Property(q => q.ContractVersion).HasMaxLength(40).IsRequired();
        builder.Property(q => q.VariantId).HasMaxLength(40).IsRequired();
        builder.Property(q => q.TargetDate).HasMaxLength(10).IsRequired();
        builder.OwnsMany(q => q.Shortages, shortage =>
        {
            shortage.ToJson("shortages");
            shortage.Property(s => s.Needed).HasPrecision(18, 3);
            shortage.Property(s => s.Have).HasPrecision(18, 3);
        });
        builder.HasIndex(q => new { q.TenantId, q.VariantId, q.CreatedAt });
        builder.HasIndex(q => q.ExpiresAt);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(q => q.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
