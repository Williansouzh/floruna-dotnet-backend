using Floruna.Domain.I18n;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class TranslationOverrideConfiguration : IEntityTypeConfiguration<TranslationOverride>
{
    public void Configure(EntityTypeBuilder<TranslationOverride> builder)
    {
        builder.ToTable("translation_overrides");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Id).ValueGeneratedNever();
        builder.Property(o => o.Locale).HasMaxLength(10).IsRequired();
        builder.Property(o => o.Key).HasMaxLength(TranslationOverride.MaxKey).IsRequired();
        builder.Property(o => o.Value).HasMaxLength(TranslationOverride.MaxValue).IsRequired();
        builder.Property(o => o.BaselineHash).HasMaxLength(TranslationOverride.MaxHash).IsRequired();
        // Uma tradução por chave por idioma; é também o alvo do ON CONFLICT do upsert.
        builder.HasIndex(o => new { o.Locale, o.Key }).IsUnique();
    }
}
