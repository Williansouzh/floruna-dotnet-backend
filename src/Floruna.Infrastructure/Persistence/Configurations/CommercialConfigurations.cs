using Floruna.Domain.Commercial;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class FlowerSubscriptionPlanConfiguration : IEntityTypeConfiguration<FlowerSubscriptionPlan>
{
    public void Configure(EntityTypeBuilder<FlowerSubscriptionPlan> builder)
    {
        builder.ToTable("subscription_plans", t => t.HasCheckConstraint("ck_subscription_plans_price", "price >= 1"));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Name).HasMaxLength(120).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(1000).IsRequired();
        builder.Property(p => p.Frequency).HasMaxLength(16).IsRequired();
        builder.PrimitiveCollection(p => p.ProductIds).HasField("_productIds").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(p => new { p.TenantId, p.Active });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FlowerSubscriptionConfiguration : IEntityTypeConfiguration<FlowerSubscription>
{
    public void Configure(EntityTypeBuilder<FlowerSubscription> builder)
    {
        builder.ToTable("flower_subscriptions", t => t.HasCheckConstraint("ck_flower_subscriptions_counts", "price_cents >= 0 AND cycles_count >= 0"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.CustomerName).HasMaxLength(120).IsRequired();
        builder.Property(s => s.CustomerEmail).HasMaxLength(254).IsRequired();
        builder.Property(s => s.CustomerPhone).HasMaxLength(40).IsRequired();
        builder.Property(s => s.DeliveryAddress).HasMaxLength(300).IsRequired();
        builder.Property(s => s.Status).HasMaxLength(16).IsRequired();
        builder.HasIndex(s => new { s.TenantId, s.Status, s.NextDeliveryAt });
        builder.HasOne<FlowerSubscriptionPlan>().WithMany().HasForeignKey(s => s.PlanId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class EventProposalConfiguration : IEntityTypeConfiguration<EventProposal>
{
    public void Configure(EntityTypeBuilder<EventProposal> builder)
    {
        builder.ToTable("event_proposals", t => t.HasCheckConstraint("ck_event_proposals_discount", "discount >= 0"));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Ignore(p => p.Total);
        builder.Property(p => p.Title).HasMaxLength(200).IsRequired();
        builder.Property(p => p.CustomerName).HasMaxLength(120).IsRequired();
        builder.Property(p => p.CustomerEmail).HasMaxLength(254).IsRequired();
        builder.Property(p => p.CustomerPhone).HasMaxLength(40).IsRequired();
        builder.Property(p => p.Venue).HasMaxLength(300).IsRequired();
        builder.Property(p => p.Status).HasMaxLength(16).IsRequired();
        builder.Property(p => p.Notes).HasMaxLength(1000).IsRequired();
        builder.OwnsMany(p => p.Items, i => i.ToJson("items"));
        builder.Navigation(p => p.Items).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(p => new { p.TenantId, p.EventDate });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
