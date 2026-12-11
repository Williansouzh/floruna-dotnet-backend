using Floruna.Domain.Fulfillments;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class FulfillmentConfiguration : IEntityTypeConfiguration<Fulfillment>
{
    public void Configure(EntityTypeBuilder<Fulfillment> builder)
    {
        builder.ToTable("fulfillments");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();
        builder.Property(f => f.Method).HasMaxLength(16).IsRequired();
        builder.Property(f => f.State).HasMaxLength(20).IsRequired();
        builder.Property(f => f.FailureReason).HasMaxLength(300).IsRequired();
        builder.OwnsMany(f => f.Lines, line => line.ToJson("lines"));
        builder.OwnsOne(f => f.Promise, promise => promise.ToJson("promise"));
        // Uma execução por pedido; o reenvio do checkout devolve a existente.
        builder.HasIndex(f => new { f.TenantId, f.OrderId }).IsUnique();
        builder.HasIndex(f => new { f.TenantId, f.State, f.ScheduledFor });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(f => f.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DeliveryTaskConfiguration : IEntityTypeConfiguration<DeliveryTask>
{
    public void Configure(EntityTypeBuilder<DeliveryTask> builder)
    {
        builder.ToTable("delivery_tasks");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.State).HasMaxLength(16).IsRequired();
        builder.Property(t => t.Courier).HasMaxLength(120).IsRequired();
        builder.Property(t => t.TrackingCode).HasMaxLength(60).IsRequired();
        builder.Property(t => t.FailureReason).HasMaxLength(300).IsRequired();
        builder.HasIndex(t => new { t.TenantId, t.FulfillmentId, t.CreatedAt });
        builder.HasIndex(t => new { t.TenantId, t.State, t.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Fulfillment>().WithMany().HasForeignKey(t => t.FulfillmentId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class StateTransitionConfiguration : IEntityTypeConfiguration<StateTransition>
{
    public void Configure(EntityTypeBuilder<StateTransition> builder)
    {
        builder.ToTable("state_transitions");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.AggregateType).HasMaxLength(40).IsRequired();
        builder.Property(t => t.AggregateId).HasMaxLength(64).IsRequired();
        builder.Property(t => t.FromState).HasMaxLength(40).IsRequired();
        builder.Property(t => t.ToState).HasMaxLength(40).IsRequired();
        builder.Property(t => t.ExpectedState).HasMaxLength(40);
        builder.Property(t => t.IdempotencyKey).HasMaxLength(120).IsRequired();
        builder.Property(t => t.ContractVersion).HasMaxLength(40).IsRequired();
        builder.Property(t => t.ActorType).HasMaxLength(16).IsRequired();
        builder.Property(t => t.ActorId).HasMaxLength(64).IsRequired();
        builder.Property(t => t.ActorRole).HasMaxLength(32).IsRequired();
        builder.Property(t => t.Reason).HasMaxLength(300).IsRequired();
        builder.Property(t => t.CorrelationId).HasMaxLength(120).IsRequired();
        builder.HasIndex(t => new { t.TenantId, t.AggregateType, t.AggregateId, t.IdempotencyKey }).IsUnique();
        builder.HasIndex(t => new { t.TenantId, t.AggregateType, t.AggregateId, t.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
