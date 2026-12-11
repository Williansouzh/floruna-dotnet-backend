using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

/// <summary>Contador diário de um evento de funil da vitrine. Agregado: sem PII, sem sessão.</summary>
internal sealed class FunnelDaily : ITenantOwned
{
    public TenantId TenantId { get; set; }

    /// <summary>Dia local da loja (<c>yyyy-MM-dd</c>).</summary>
    public string Date { get; set; } = string.Empty;

    public string Event { get; set; } = string.Empty;

    public long Count { get; set; }
}

internal sealed class FunnelDailyConfiguration : IEntityTypeConfiguration<FunnelDaily>
{
    public void Configure(EntityTypeBuilder<FunnelDaily> builder)
    {
        builder.ToTable("funnel_daily", t => t.HasCheckConstraint("ck_funnel_daily_count", "count >= 0"));
        builder.HasKey(f => new { f.TenantId, f.Date, f.Event });
        builder.Property(f => f.Date).HasMaxLength(10).IsRequired();
        builder.Property(f => f.Event).HasMaxLength(32).IsRequired();
    }
}
