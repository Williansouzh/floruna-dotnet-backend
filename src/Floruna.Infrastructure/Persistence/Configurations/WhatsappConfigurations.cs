using Floruna.Domain.Platform;
using Floruna.Domain.Whatsapp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class WhatsappConfigConfiguration : IEntityTypeConfiguration<WhatsappConfig>
{
    public void Configure(EntityTypeBuilder<WhatsappConfig> builder)
    {
        builder.ToTable("whatsapp_configs");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.WabaId).HasMaxLength(WhatsappConfig.MaxWabaId).IsRequired();
        builder.Property(c => c.PhoneNumberId).HasMaxLength(WhatsappConfig.MaxPhoneNumberId);
        builder.Property(c => c.DisplayNumber).HasMaxLength(WhatsappConfig.MaxDisplayNumber).IsRequired();
        builder.Property(c => c.AccessTokenEncrypted).HasMaxLength(2_000).IsRequired();
        builder.OwnsMany(c => c.Templates, t => t.ToJson("templates"));
        builder.Navigation(c => c.Templates).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(c => c.TenantId).IsUnique();
        // Um número atende UMA loja: sem isso, a mensagem de um cliente poderia ser atribuída à loja errada.
        builder.HasIndex(c => c.PhoneNumberId).IsUnique().HasFilter("phone_number_id IS NOT NULL");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ConversationRefConfiguration : IEntityTypeConfiguration<ConversationRef>
{
    public void Configure(EntityTypeBuilder<ConversationRef> builder)
    {
        builder.ToTable("conversation_refs");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Channel).HasMaxLength(16).IsRequired();
        builder.Property(c => c.ExternalId).HasMaxLength(60).IsRequired();
        builder.Property(c => c.PhoneNumberId).HasMaxLength(60).IsRequired();
        builder.Property(c => c.ExternalConversationId).HasMaxLength(120);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Consent).HasMaxLength(16).IsRequired();
        builder.Property(c => c.ConsentSource).HasMaxLength(120).IsRequired();
        builder.Property(c => c.HandoffReason).HasMaxLength(200).IsRequired();
        // Uma referência por contato e canal: a conversa reabre, não se multiplica.
        builder.HasIndex(c => new { c.TenantId, c.Channel, c.ExternalId }).IsUnique();
        builder.HasIndex(c => new { c.TenantId, c.State, c.UpdatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
