using Floruna.Domain.Crm;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class CustomerReminderConfiguration : IEntityTypeConfiguration<CustomerReminder>
{
    public void Configure(EntityTypeBuilder<CustomerReminder> builder)
    {
        builder.ToTable("customer_reminders");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.CustomerEmail).HasMaxLength(254).IsRequired();
        builder.Property(r => r.CustomerName).HasMaxLength(100).IsRequired();
        builder.Property(r => r.CustomerPhone).HasMaxLength(30).IsRequired();
        builder.Property(r => r.Occasion).HasMaxLength(16).IsRequired();
        builder.Property(r => r.Notes).HasMaxLength(500).IsRequired();
        builder.HasIndex(r => new { r.TenantId, r.NextDate, r.Active });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
