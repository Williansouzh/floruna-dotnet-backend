using Floruna.Domain.Fiscal;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class FiscalProfileConfiguration : IEntityTypeConfiguration<FiscalProfile>
{
    public void Configure(EntityTypeBuilder<FiscalProfile> builder)
    {
        builder.ToTable("fiscal_profiles");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Environment).HasMaxLength(16).IsRequired();
        builder.Property(p => p.Cnpj).HasMaxLength(14).IsRequired();
        builder.Property(p => p.RazaoSocial).HasMaxLength(160).IsRequired();
        builder.Property(p => p.InscricaoEstadual).HasMaxLength(30).IsRequired();
        builder.Property(p => p.Regime).HasMaxLength(10).IsRequired();
        // Segredos cifrados (o certificado A1 em base64 é grande): texto livre, nunca devolvido.
        builder.Property(p => p.CertificateA1).HasColumnType("text").IsRequired();
        builder.Property(p => p.CertificatePassword).HasColumnType("text").IsRequired();
        builder.Property(p => p.Csc).HasColumnType("text").IsRequired();
        builder.Property(p => p.CscId).HasMaxLength(40).IsRequired();
        builder.Property(p => p.ProviderRef).HasMaxLength(120).IsRequired();
        builder.Property(p => p.DocTypeDefault).HasMaxLength(8).IsRequired();
        builder.Property(p => p.Street).HasMaxLength(200).IsRequired();
        builder.Property(p => p.Number).HasMaxLength(30).IsRequired();
        builder.Property(p => p.Complement).HasMaxLength(120).IsRequired();
        builder.Property(p => p.Neighborhood).HasMaxLength(120).IsRequired();
        builder.Property(p => p.City).HasMaxLength(120).IsRequired();
        builder.Property(p => p.State).HasMaxLength(2).IsRequired();
        builder.Property(p => p.ZipCode).HasMaxLength(8).IsRequired();
        builder.Property(p => p.NfceSeries).HasDefaultValue(1).HasSentinel(-1);
        builder.Property(p => p.NfeSeries).HasDefaultValue(1).HasSentinel(-1);
        builder.Ignore(p => p.Numbering);
        builder.Ignore(p => p.HasCertificate);
        builder.Ignore(p => p.HasCertificatePassword);
        builder.Ignore(p => p.HasCsc);
        builder.Ignore(p => p.IsOperational);
        builder.HasIndex(p => p.TenantId).IsUnique();
        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FiscalDocumentConfiguration : IEntityTypeConfiguration<FiscalDocument>
{
    public void Configure(EntityTypeBuilder<FiscalDocument> builder)
    {
        builder.ToTable("fiscal_documents");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).ValueGeneratedNever();
        builder.Property(d => d.DocType).HasMaxLength(8).IsRequired();
        builder.Property(d => d.BuyerCnpj).HasMaxLength(14).IsRequired();
        builder.Property(d => d.Status).HasMaxLength(16).IsRequired();
        builder.Property(d => d.LastError).HasMaxLength(500).IsRequired();
        builder.Property(d => d.ProviderId).HasMaxLength(120).IsRequired();
        builder.Property(d => d.Chave).HasMaxLength(60).IsRequired();
        builder.Property(d => d.Numero).HasMaxLength(20).IsRequired();
        builder.Property(d => d.Serie).HasMaxLength(10).IsRequired();
        builder.Property(d => d.Protocolo).HasMaxLength(40).IsRequired();
        builder.Property(d => d.DanfeUrl).HasMaxLength(500).IsRequired();
        builder.Property(d => d.XmlUrl).HasMaxLength(500).IsRequired();
        // Um documento por pedido (referência por id, sem navegação entre agregados).
        builder.HasIndex(d => new { d.TenantId, d.OrderId }).IsUnique();
        builder.HasIndex(d => new { d.TenantId, d.Status });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FiscalXmlConfiguration : IEntityTypeConfiguration<FiscalXml>
{
    public void Configure(EntityTypeBuilder<FiscalXml> builder)
    {
        builder.ToTable("fiscal_xmls");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Chave).HasMaxLength(60).IsRequired();
        builder.Property(x => x.Xml).HasColumnType("text").IsRequired();
        builder.Property(x => x.CancellationXml).HasColumnType("text");
        builder.HasIndex(x => new { x.TenantId, x.Chave }).IsUnique();
        builder.HasIndex(x => new { x.TenantId, x.OrderId });
        builder.HasIndex(x => new { x.TenantId, x.AuthorizedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
