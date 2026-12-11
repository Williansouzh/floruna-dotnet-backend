using Floruna.Domain.Platform;
using Floruna.Domain.Settings;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Settings;

internal sealed class StoreSettingsConfiguration : IEntityTypeConfiguration<StoreSettings>
{
    public void Configure(EntityTypeBuilder<StoreSettings> builder)
    {
        builder.ToTable("store_settings", t =>
        {
            t.HasCheckConstraint("ck_store_settings_money_non_negative", "gift_card_price_cents >= 0 AND delivery_fee_cents >= 0");
            t.HasCheckConstraint("ck_store_settings_cutoff_hour", "delivery_time_cutoff_hour BETWEEN 0 AND 23");
        });
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.HasIndex(s => s.TenantId).IsUnique();
        builder.Property(s => s.AlertEmails).HasMaxLength(2000).IsRequired();
        builder.Property(s => s.WhatsappNumber).HasMaxLength(40).IsRequired();
        builder.Property(s => s.DailyPickProductId).HasMaxLength(64).IsRequired();
        builder.Property(s => s.BouquetApprovalOnTimeout).HasMaxLength(8).IsRequired();
        builder.Property(s => s.InventorySourceOfTruth).HasMaxLength(16).IsRequired();
        builder.Property(s => s.ThemeJson).HasColumnType("jsonb").IsRequired();
        builder.Property(s => s.HomeSectionsJson).HasColumnType("jsonb").IsRequired();
        builder.Property(s => s.SavedThemesJson).HasColumnType("jsonb").IsRequired();
        builder.Property(s => s.OrderFieldsJson).HasColumnType("jsonb").IsRequired();
        builder.Property(s => s.MessageTemplatesJson).HasColumnType("jsonb").IsRequired();
        builder.HasOne<Tenant>().WithOne().HasForeignKey<StoreSettings>(s => s.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class StoreSettingsRepository(FlorunaDbContext db) : IStoreSettingsRepository
{
    public void Add(StoreSettings settings) => db.Set<StoreSettings>().Add(settings);

    public Task<StoreSettings?> GetAsync(CancellationToken cancellationToken) =>
        db.Set<StoreSettings>().FirstOrDefaultAsync(cancellationToken);
}
