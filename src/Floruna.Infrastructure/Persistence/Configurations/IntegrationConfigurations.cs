using Floruna.Domain.Integrations;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal static class StringListMapping
{
    /// <summary>Lista de textos guardada como <c>text[]</c> do Postgres (os valores não contêm vírgula nem chave).</summary>
    public static PropertyBuilder<IReadOnlyList<string>> AsTextArray(this PropertyBuilder<IReadOnlyList<string>> property) =>
        property
            .HasConversion(
                list => list.ToArray(),
                array => array.ToList(),
                new ValueComparer<IReadOnlyList<string>>(
                    (a, b) => a!.SequenceEqual(b!),
                    list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                    list => list.ToList()))
            .HasColumnType("text[]");
}

internal sealed class IntegrationConfigConfiguration : IEntityTypeConfiguration<IntegrationConfig>
{
    public void Configure(EntityTypeBuilder<IntegrationConfig> builder)
    {
        builder.ToTable("integration_configs");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.WebhookUrl).HasMaxLength(2_000).IsRequired();
        builder.Property(c => c.WebhookSecretEncrypted).HasMaxLength(500).IsRequired();
        builder.Property(c => c.WebhookEvents).AsTextArray().IsRequired();
        builder.Property(c => c.LastDeliveryError).HasMaxLength(WebhookSubscription.MaxError).IsRequired();
        builder.HasIndex(c => c.TenantId).IsUnique();
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class WebhookSubscriptionConfiguration : IEntityTypeConfiguration<WebhookSubscription>
{
    public void Configure(EntityTypeBuilder<WebhookSubscription> builder)
    {
        builder.ToTable("webhook_subscriptions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Url).HasMaxLength(2_000).IsRequired();
        builder.Property(s => s.SecretEncrypted).HasMaxLength(500).IsRequired();
        builder.Property(s => s.Events).AsTextArray().IsRequired();
        builder.Property(s => s.State).HasMaxLength(16).IsRequired();
        builder.Property(s => s.LastDeliveryError).HasMaxLength(WebhookSubscription.MaxError).IsRequired();
        builder.HasIndex(s => new { s.TenantId, s.Url }).IsUnique();
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
