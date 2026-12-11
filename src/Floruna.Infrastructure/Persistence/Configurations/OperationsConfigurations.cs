using Floruna.Domain.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class AppLogConfiguration : IEntityTypeConfiguration<AppLog>
{
    public void Configure(EntityTypeBuilder<AppLog> builder)
    {
        builder.ToTable("app_logs");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.Level).HasMaxLength(8).IsRequired();
        builder.Property(l => l.Context).HasMaxLength(300).IsRequired();
        builder.Property(l => l.Message).HasMaxLength(AppLog.MaxMessage + 1).IsRequired();
        builder.Property(l => l.Stack).HasMaxLength(AppLog.MaxStack + 1).IsRequired();
        builder.Property(l => l.TenantSlug).HasMaxLength(100).IsRequired();
        builder.Property(l => l.RequestId).HasMaxLength(128).IsRequired();
        builder.HasIndex(l => l.CreatedAt);
        builder.HasIndex(l => new { l.Level, l.CreatedAt });
        builder.HasIndex(l => new { l.TenantSlug, l.CreatedAt });
    }
}
