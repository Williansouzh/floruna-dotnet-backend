using System.Text.Json;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

/// <summary>
/// Mapeamento fica FORA da entidade (Fluent API): o domínio não ganha
/// atributos de banco. Isso é "persistence ignorance".
/// </summary>
internal sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web);

    private static StoreProfile ReadProfile(string json)
    {
        var read = JsonSerializer.Deserialize<StoreProfile>(json, ProfileJson);
        return read is null ? StoreProfile.Empty : read with { Occasions = read.Occasions ?? [], Region = read.Region ?? string.Empty };
    }

    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.ToTable("tenants");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();

        builder.Property(t => t.Name).HasMaxLength(80).IsRequired();
        builder.Property(t => t.Slug)
            .HasConversion(slug => slug.Value, value => TenantSlug.FromPersistence(value))
            .HasMaxLength(40)
            .IsRequired();
        builder.HasIndex(t => t.Slug).IsUnique();

        builder.Property(t => t.CustomDomain).HasMaxLength(253);
        builder.Property(t => t.CustomDomainToken).HasMaxLength(64);
        // Único só entre VERIFICADOS: um pedido pendente (de quem não provou posse)
        // não pode bloquear o dono real do domínio.
        builder.HasIndex(t => t.CustomDomain).IsUnique().HasFilter("custom_domain IS NOT NULL AND custom_domain_verified");

        builder.Property(t => t.ReferralCode).HasMaxLength(24).IsRequired();
        builder.HasIndex(t => t.ReferralCode).IsUnique();

        builder.Property(t => t.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(t => t.TimeZone).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Locale).HasMaxLength(10).IsRequired();

        builder.Property(t => t.SupportedLocales)
            .HasConversion(
                list => string.Join(',', list),
                text => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                new ValueComparer<IReadOnlyList<string>>(
                    (a, b) => a!.SequenceEqual(b!),
                    list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                    list => list.ToList()))
            .HasMaxLength(64)
            .IsRequired();

        // Perfil do onboarding: documento pequeno e sem consulta própria, guardado como JSON em texto.
        builder.Property(t => t.Profile)
            .HasConversion(
                profile => JsonSerializer.Serialize(profile, ProfileJson),
                json => ReadProfile(json),
                new ValueComparer<StoreProfile>(
                    (a, b) => JsonSerializer.Serialize(a, ProfileJson) == JsonSerializer.Serialize(b, ProfileJson),
                    profile => JsonSerializer.Serialize(profile, ProfileJson).GetHashCode(StringComparison.Ordinal),
                    profile => ReadProfile(JsonSerializer.Serialize(profile, ProfileJson))))
            .HasColumnType("text")
            .IsRequired();

        builder.Property(t => t.SubscriptionId).HasMaxLength(64);
        builder.Property(t => t.PendingPlan).HasMaxLength(16);
        // Cobertura de /tenants/public-stats e das listagens por data de publicação.
        builder.HasIndex(t => t.GoLiveAt);
        builder.HasIndex(t => t.SubscriptionId).HasFilter("subscription_id IS NOT NULL");
    }
}
