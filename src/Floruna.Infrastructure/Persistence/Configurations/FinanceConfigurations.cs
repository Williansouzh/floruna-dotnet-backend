using Floruna.Domain.Finance;
using Floruna.Domain.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Persistence.Configurations;

internal sealed class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> builder)
    {
        builder.ToTable("suppliers");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Name).HasMaxLength(120).IsRequired();
        builder.Property(s => s.TradeName).HasMaxLength(120).IsRequired();
        builder.Property(s => s.Document).HasMaxLength(32).IsRequired();
        builder.Property(s => s.Email).HasMaxLength(254).IsRequired();
        builder.Property(s => s.Phone).HasMaxLength(40).IsRequired();
        builder.Property(s => s.ContactName).HasMaxLength(120).IsRequired();
        builder.Property(s => s.Address).HasMaxLength(300).IsRequired();
        builder.Property(s => s.PaymentTerms).HasMaxLength(200).IsRequired();
        builder.Property(s => s.Notes).HasMaxLength(1000).IsRequired();
        builder.HasIndex(s => new { s.TenantId, s.Name });
        // CNPJ/CPF único por loja quando informado (como o índice parcial do Nest).
        builder.HasIndex(s => new { s.TenantId, s.Document }).IsUnique().HasFilter("document <> ''").HasDatabaseName("ux_suppliers_document");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FinancialCategoryConfiguration : IEntityTypeConfiguration<FinancialCategory>
{
    public void Configure(EntityTypeBuilder<FinancialCategory> builder)
    {
        builder.ToTable("financial_categories");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Direction).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Name).HasMaxLength(120).IsRequired();
        builder.Property(c => c.Color).HasMaxLength(16).IsRequired();
        builder.Property(c => c.SystemKey).HasMaxLength(32).IsRequired();
        builder.HasIndex(c => new { c.TenantId, c.SystemKey }).IsUnique().HasFilter("system_key <> ''").HasDatabaseName("ux_financial_categories_system_key");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CashAccountConfiguration : IEntityTypeConfiguration<CashAccount>
{
    public void Configure(EntityTypeBuilder<CashAccount> builder)
    {
        builder.ToTable("cash_accounts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Name).HasMaxLength(120).IsRequired();
        builder.Property(a => a.Type).HasMaxLength(16).IsRequired();
        builder.Property(a => a.SystemKey).HasMaxLength(32).IsRequired();
        builder.HasIndex(a => new { a.TenantId, a.SystemKey }).IsUnique().HasFilter("system_key <> ''").HasDatabaseName("ux_cash_accounts_system_key");
        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FinancialEntryConfiguration : IEntityTypeConfiguration<FinancialEntry>
{
    public void Configure(EntityTypeBuilder<FinancialEntry> builder)
    {
        builder.ToTable("financial_entries", t =>
        {
            t.HasCheckConstraint("ck_financial_entries_amounts", "original_amount >= 1 AND net_amount >= 0 AND settled_amount >= 0 AND open_amount >= 0");
            t.HasCheckConstraint("ck_financial_entries_balance", "settled_amount + open_amount = net_amount");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.Direction).HasMaxLength(16).IsRequired();
        builder.Property(e => e.Description).HasMaxLength(300).IsRequired();
        builder.Property(e => e.CounterpartType).HasMaxLength(32).IsRequired();
        builder.Property(e => e.CounterpartId).HasMaxLength(64).IsRequired();
        builder.Property(e => e.CounterpartName).HasMaxLength(200).IsRequired();
        builder.Property(e => e.Status).HasMaxLength(16).IsRequired();
        builder.Property(e => e.Notes).HasMaxLength(1000).IsRequired();
        builder.Property(e => e.CreatedBy).HasMaxLength(120).IsRequired();
        builder.Property(e => e.CancellationReason).HasMaxLength(500).IsRequired();
        builder.Ignore(e => e.Origin);
        builder.Property(e => e.OriginType).HasMaxLength(16).IsRequired();
        builder.Property(e => e.OriginId).HasMaxLength(64).IsRequired();
        builder.Property(e => e.OriginSourceKey).HasMaxLength(200).IsRequired();
        // A chave da origem é única por loja: gerar o título de novo nunca duplica.
        builder.HasIndex(e => new { e.TenantId, e.OriginSourceKey }).IsUnique().HasDatabaseName("ux_financial_entries_source_key");
        builder.HasIndex(e => new { e.TenantId, e.Direction, e.Status, e.DueDate });
        builder.HasOne<FinancialCategory>().WithMany().HasForeignKey(e => e.CategoryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FinancialSettlementConfiguration : IEntityTypeConfiguration<FinancialSettlement>
{
    public void Configure(EntityTypeBuilder<FinancialSettlement> builder)
    {
        builder.ToTable("financial_settlements", t => t.HasCheckConstraint("ck_financial_settlements_amount", "amount >= 1"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Type).HasMaxLength(16).IsRequired();
        builder.Property(s => s.PaymentMethod).HasMaxLength(32).IsRequired();
        builder.Property(s => s.Provider).HasMaxLength(32).IsRequired();
        builder.Property(s => s.ProviderReference).HasMaxLength(120).IsRequired();
        builder.Property(s => s.CashSessionId).HasMaxLength(64).IsRequired();
        builder.Property(s => s.SourceKey).HasMaxLength(200).IsRequired();
        builder.Property(s => s.Note).HasMaxLength(500).IsRequired();
        builder.Property(s => s.CreatedBy).HasMaxLength(120).IsRequired();
        builder.HasIndex(s => new { s.TenantId, s.SourceKey }).IsUnique();
        builder.HasIndex(s => new { s.TenantId, s.CashAccountId, s.OccurredAt });
        builder.HasIndex(s => s.EntryId);
        builder.HasOne<FinancialEntry>().WithMany().HasForeignKey(s => s.EntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CashAccount>().WithMany().HasForeignKey(s => s.CashAccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrder>
{
    public void Configure(EntityTypeBuilder<PurchaseOrder> builder)
    {
        builder.ToTable("purchase_orders", t => t.HasCheckConstraint("ck_purchase_orders_total", "total >= 1 AND freight_amount >= 0 AND discount_amount >= 0"));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Number).HasMaxLength(32).IsRequired();
        builder.Property(p => p.SupplierName).HasMaxLength(120).IsRequired();
        builder.Property(p => p.Status).HasMaxLength(24).IsRequired();
        builder.Property(p => p.Notes).HasMaxLength(1000).IsRequired();
        builder.Property(p => p.CreatedBy).HasMaxLength(120).IsRequired();
        builder.OwnsMany(p => p.Items, i => i.ToJson("items"));
        builder.OwnsMany(p => p.PaymentPlan, i => i.ToJson("payment_plan"));
        builder.Navigation(p => p.Items).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(p => p.PaymentPlan).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.PrimitiveCollection(p => p.PayableEntryIds).HasField("_payableEntryIds").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(p => new { p.TenantId, p.Number }).IsUnique();
        builder.HasIndex(p => new { p.TenantId, p.CreatedAt });
        builder.HasOne<Supplier>().WithMany().HasForeignKey(p => p.SupplierId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class GoodsReceiptConfiguration : IEntityTypeConfiguration<GoodsReceipt>
{
    public void Configure(EntityTypeBuilder<GoodsReceipt> builder)
    {
        builder.ToTable("goods_receipts");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Notes).HasMaxLength(300).IsRequired();
        builder.Property(r => r.ReceivedBy).HasMaxLength(120).IsRequired();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(120).IsRequired();
        builder.OwnsMany(r => r.Lines, l => l.ToJson("lines"));
        builder.Navigation(r => r.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(r => new { r.TenantId, r.IdempotencyKey }).IsUnique();
        builder.HasIndex(r => new { r.TenantId, r.PurchaseOrderId, r.ReceivedAt });
        builder.HasOne<PurchaseOrder>().WithMany().HasForeignKey(r => r.PurchaseOrderId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
