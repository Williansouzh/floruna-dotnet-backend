using Floruna.Domain.Communications;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Id).ValueGeneratedNever();
        builder.Property(n => n.EventType).HasMaxLength(100).IsRequired();
        builder.Property(n => n.AggregateType).HasMaxLength(40).IsRequired();
        builder.Property(n => n.Channel).HasMaxLength(16).IsRequired();
        builder.Property(n => n.TemplateKey).HasMaxLength(60).IsRequired();
        builder.Property(n => n.Subject).HasMaxLength(200).IsRequired();
        builder.Property(n => n.RecipientMasked).HasMaxLength(120).IsRequired();
        builder.Property(n => n.State).HasMaxLength(16).IsRequired();
        builder.Property(n => n.LastError).HasMaxLength(300).IsRequired();
        builder.Property(n => n.ContextJson).HasColumnType("jsonb").IsRequired();
        builder.Property(n => n.IdempotencyKey).HasMaxLength(200).IsRequired();
        builder.HasIndex(n => new { n.TenantId, n.IdempotencyKey }).IsUnique();
        builder.HasIndex(n => new { n.TenantId, n.State, n.NextAttemptAt, n.LeaseUntil });
        builder.HasIndex(n => new { n.TenantId, n.AggregateId, n.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(n => n.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("webhook_deliveries");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).ValueGeneratedNever();
        builder.Property(w => w.EventType).HasMaxLength(100).IsRequired();
        builder.Property(w => w.EventId).HasMaxLength(100).IsRequired();
        builder.Property(w => w.PayloadJson).HasColumnType("jsonb").IsRequired();
        builder.Property(w => w.State).HasMaxLength(16).IsRequired();
        builder.Property(w => w.LastError).HasMaxLength(300).IsRequired();
        builder.HasIndex(w => new { w.TenantId, w.SubscriptionId, w.EventId }).IsUnique();
        builder.HasIndex(w => new { w.TenantId, w.State, w.NextAttemptAt, w.LeaseUntil });
        builder.HasIndex(w => new { w.TenantId, w.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(w => w.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DeliveryAttemptConfiguration : IEntityTypeConfiguration<DeliveryAttempt>
{
    public void Configure(EntityTypeBuilder<DeliveryAttempt> builder)
    {
        builder.ToTable("delivery_attempts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.TargetType).HasMaxLength(16).IsRequired();
        builder.Property(a => a.Outcome).HasMaxLength(16).IsRequired();
        builder.Property(a => a.Detail).HasMaxLength(DeliveryAttempt.MaxDetail).IsRequired();
        builder.HasIndex(a => new { a.TenantId, a.TargetType, a.TargetId, a.Attempt }).IsUnique();
        builder.HasIndex(a => a.CreatedAt);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class NotificationTemplateConfiguration : IEntityTypeConfiguration<NotificationTemplate>
{
    public void Configure(EntityTypeBuilder<NotificationTemplate> builder)
    {
        builder.ToTable("notification_templates");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Key).HasMaxLength(60).IsRequired();
        builder.Property(t => t.Subject).HasMaxLength(NotificationTemplate.MaxSubject).IsRequired();
        builder.Property(t => t.Body).HasMaxLength(NotificationTemplate.MaxBody).IsRequired();
        builder.Property(t => t.Source).HasMaxLength(16).IsRequired();
        builder.HasIndex(t => new { t.TenantId, t.Key, t.Version }).IsUnique();
        // Uma versão em uso por chave: o banco decide a corrida entre dois publicadores.
        builder.HasIndex(t => new { t.TenantId, t.Key }).IsUnique().HasFilter("active");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
