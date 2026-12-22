using System.Reflection;
using Floruna.Application.Abstractions;
using Floruna.Domain.Audit;
using Floruna.Domain.Catalog;
using Floruna.Domain.Customers;
using Floruna.Domain.Delivery;
using Floruna.Domain.Identity;
using Floruna.Domain.Inventory;
using Floruna.Domain.Ordering;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;
using Floruna.Domain.Promotions;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Floruna.Infrastructure.Persistence;

/// <summary>
/// O DbContext JÁ É um Unit of Work (rastreia mudanças e grava tudo num
/// SaveChanges) e cada DbSet já é um repositório genérico. Mesmo assim, o
/// domínio só enxerga as interfaces <see cref="IUnitOfWork"/> e os
/// repositórios por agregado, que expõem só o que o negócio precisa.
/// </summary>
public sealed class FlorunaDbContext(DbContextOptions<FlorunaDbContext> options, ITenantContext tenantContext)
    : DbContext(options), IUnitOfWork
{
    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<StaffUser> StaffUsers => Set<StaffUser>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<SingleUseToken> SingleUseTokens => Set<SingleUseToken>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<Product> Products => Set<Product>();

    public DbSet<Category> Categories => Set<Category>();

    public DbSet<Collection> Collections => Set<Collection>();

    public DbSet<StockItem> StockItems => Set<StockItem>();

    public DbSet<StockLot> StockLots => Set<StockLot>();

    public DbSet<StockMovement> StockMovements => Set<StockMovement>();

    public DbSet<StockReservation> StockReservations => Set<StockReservation>();

    public DbSet<Coupon> Coupons => Set<Coupon>();

    public DbSet<CouponRedemption> CouponRedemptions => Set<CouponRedemption>();

    public DbSet<DeliveryZone> DeliveryZones => Set<DeliveryZone>();

    public DbSet<CapacityRule> CapacityRules => Set<CapacityRule>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<PaymentIntent> PaymentIntents => Set<PaymentIntent>();

    public DbSet<PaymentSettings> PaymentSettings => Set<PaymentSettings>();

    public DbSet<PaymentNotification> PaymentNotifications => Set<PaymentNotification>();

    public DbSet<Refund> Refunds => Set<Refund>();

    public DbSet<Domain.Workshops.Workshop> Workshops => Set<Domain.Workshops.Workshop>();

    public DbSet<Domain.Workshops.WorkshopRegistration> WorkshopRegistrations => Set<Domain.Workshops.WorkshopRegistration>();

    public DbSet<Domain.Pos.CashSession> CashSessions => Set<Domain.Pos.CashSession>();

    public DbSet<Domain.CustomOrders.CustomOrderRequest> CustomOrderRequests => Set<Domain.CustomOrders.CustomOrderRequest>();

    public DbSet<Domain.CustomOrders.CustomQuote> CustomQuotes => Set<Domain.CustomOrders.CustomQuote>();

    public DbSet<Domain.Substitutions.SubstitutionPolicy> SubstitutionPolicies => Set<Domain.Substitutions.SubstitutionPolicy>();

    public DbSet<Domain.Substitutions.SubstitutionProposal> SubstitutionProposals => Set<Domain.Substitutions.SubstitutionProposal>();

    public DbSet<Domain.Loyalty.LoyaltyProgram> LoyaltyPrograms => Set<Domain.Loyalty.LoyaltyProgram>();

    public DbSet<Domain.Loyalty.LoyaltyAccount> LoyaltyAccounts => Set<Domain.Loyalty.LoyaltyAccount>();

    public DbSet<Domain.Loyalty.LoyaltyEntry> LoyaltyEntries => Set<Domain.Loyalty.LoyaltyEntry>();

    public DbSet<Domain.Storefront.Campaign> Campaigns => Set<Domain.Storefront.Campaign>();

    public DbSet<Domain.Storefront.Review> Reviews => Set<Domain.Storefront.Review>();

    public DbSet<Domain.Storefront.ShowcaseItem> ShowcaseItems => Set<Domain.Storefront.ShowcaseItem>();

    public DbSet<Domain.Storefront.PickupPoint> PickupPoints => Set<Domain.Storefront.PickupPoint>();

    public DbSet<Domain.Storefront.StorefrontSettings> StorefrontSettings => Set<Domain.Storefront.StorefrontSettings>();

    public DbSet<Domain.Finance.Supplier> Suppliers => Set<Domain.Finance.Supplier>();

    public DbSet<Domain.Finance.FinancialCategory> FinancialCategories => Set<Domain.Finance.FinancialCategory>();

    public DbSet<Domain.Finance.CashAccount> CashAccounts => Set<Domain.Finance.CashAccount>();

    public DbSet<Domain.Finance.FinancialEntry> FinancialEntries => Set<Domain.Finance.FinancialEntry>();

    public DbSet<Domain.Finance.FinancialSettlement> FinancialSettlements => Set<Domain.Finance.FinancialSettlement>();

    public DbSet<Domain.Finance.PurchaseOrder> PurchaseOrders => Set<Domain.Finance.PurchaseOrder>();

    public DbSet<Domain.Finance.GoodsReceipt> GoodsReceipts => Set<Domain.Finance.GoodsReceipt>();

    public DbSet<Domain.Crm.CustomerReminder> CustomerReminders => Set<Domain.Crm.CustomerReminder>();

    public DbSet<Domain.Commercial.FlowerSubscriptionPlan> SubscriptionPlans => Set<Domain.Commercial.FlowerSubscriptionPlan>();

    public DbSet<Domain.Commercial.FlowerSubscription> FlowerSubscriptions => Set<Domain.Commercial.FlowerSubscription>();

    public DbSet<Domain.Commercial.EventProposal> EventProposals => Set<Domain.Commercial.EventProposal>();

    public DbSet<Domain.Inventory.InventoryItem> InventoryItems => Set<Domain.Inventory.InventoryItem>();

    public DbSet<Domain.Inventory.VariantInventoryLink> VariantInventoryLinks => Set<Domain.Inventory.VariantInventoryLink>();

    public DbSet<Domain.Inventory.InventoryLot> InventoryLots => Set<Domain.Inventory.InventoryLot>();

    public DbSet<Domain.Compositions.CompositionTemplate> CompositionTemplates => Set<Domain.Compositions.CompositionTemplate>();

    public DbSet<Domain.Compositions.CompositionVersion> CompositionVersions => Set<Domain.Compositions.CompositionVersion>();

    public DbSet<Domain.Production.AssemblyJob> AssemblyJobs => Set<Domain.Production.AssemblyJob>();

    public DbSet<Domain.Production.MaterialAllocation> MaterialAllocations => Set<Domain.Production.MaterialAllocation>();

    public DbSet<Domain.Production.MaterialConsumption> MaterialConsumptions => Set<Domain.Production.MaterialConsumption>();

    public DbSet<Domain.Production.WasteRecord> WasteRecords => Set<Domain.Production.WasteRecord>();

    public DbSet<Domain.Fulfillments.Fulfillment> Fulfillments => Set<Domain.Fulfillments.Fulfillment>();

    public DbSet<Domain.Fulfillments.DeliveryTask> DeliveryTasks => Set<Domain.Fulfillments.DeliveryTask>();

    public DbSet<Domain.Fulfillments.StateTransition> StateTransitions => Set<Domain.Fulfillments.StateTransition>();

    public DbSet<Domain.Communications.Notification> Notifications => Set<Domain.Communications.Notification>();

    public DbSet<Domain.Communications.WebhookDelivery> WebhookDeliveries => Set<Domain.Communications.WebhookDelivery>();

    public DbSet<Domain.Communications.DeliveryAttempt> DeliveryAttempts => Set<Domain.Communications.DeliveryAttempt>();

    public DbSet<Domain.Communications.NotificationTemplate> NotificationTemplates => Set<Domain.Communications.NotificationTemplate>();

    public DbSet<Domain.I18n.TranslationOverride> TranslationOverrides => Set<Domain.I18n.TranslationOverride>();

    public DbSet<Domain.Whatsapp.WhatsappConfig> WhatsappConfigs => Set<Domain.Whatsapp.WhatsappConfig>();

    public DbSet<Domain.Whatsapp.ConversationRef> ConversationRefs => Set<Domain.Whatsapp.ConversationRef>();

    public DbSet<Domain.Integrations.IntegrationConfig> IntegrationConfigs => Set<Domain.Integrations.IntegrationConfig>();

    public DbSet<Domain.Integrations.WebhookSubscription> WebhookSubscriptions => Set<Domain.Integrations.WebhookSubscription>();

    public DbSet<Domain.Shipping.ShippingConnection> ShippingConnections => Set<Domain.Shipping.ShippingConnection>();

    public DbSet<Domain.Shipping.ShippingLabel> ShippingLabels => Set<Domain.Shipping.ShippingLabel>();

    public DbSet<Domain.Shipping.ShippingSettings> ShippingSettings => Set<Domain.Shipping.ShippingSettings>();

    public DbSet<Domain.Fiscal.FiscalProfile> FiscalProfiles => Set<Domain.Fiscal.FiscalProfile>();

    public DbSet<Domain.Fiscal.FiscalXml> FiscalXmls => Set<Domain.Fiscal.FiscalXml>();

    public DbSet<Domain.Fiscal.FiscalDocument> FiscalDocuments => Set<Domain.Fiscal.FiscalDocument>();

    public DbSet<Domain.Operations.AppLog> AppLogs => Set<Domain.Operations.AppLog>();

    public DbSet<Domain.Availability.AvailabilityQuote> AvailabilityQuotes => Set<Domain.Availability.AvailabilityQuote>();

    internal DbSet<Configurations.DeliverySlotUsage> DeliverySlotUsage => Set<Configurations.DeliverySlotUsage>();

    internal DbSet<Configurations.FunnelDaily> FunnelDaily => Set<Configurations.FunnelDaily>();

    internal DbSet<Outbox.OutboxMessage> OutboxMessages => Set<Outbox.OutboxMessage>();

    internal DbSet<Outbox.OutboxReceipt> OutboxReceipts => Set<Outbox.OutboxReceipt>();

    /// <summary>Contadores de tentativas de login. Global (a chave já embute a loja).</summary>
    internal DbSet<Security.LoginAttemptBucket> LoginAttempts => Set<Security.LoginAttemptBucket>();

    /// <summary>
    /// Lido pelo EF a CADA consulta (vira parâmetro SQL). Sem loja no
    /// contexto, lança <see cref="TenantContextMissingException"/>: o
    /// esquecimento vira erro, nunca vazamento entre lojas (fail-closed).
    /// </summary>
    internal TenantId CurrentTenantId => tenantContext.RequiredTenantId;

    internal ITenantContext TenantContext => tenantContext;

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            // Tradução da linguagem do banco para a da aplicação.
            throw new UniqueConstraintViolationException(pg.ConstraintName ?? "unknown", ex);
        }
    }

    /// <summary>
    /// Transação explícita. Sem retry automático DE PROPÓSITO: repetir o bloco
    /// re-aplicaria regras em objetos de domínio já alterados em memória (ex.: tirar
    /// do lote duas vezes). Falha transitória vira erro; quem chama repete com a
    /// MESMA chave de idempotência (ver ADR 0004).
    /// </summary>
    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Database.CurrentTransaction is not null)
        {
            return await work(cancellationToken); // já dentro de uma transação: participa dela
        }

        await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await work(cancellationToken);
            if (result is SharedKernel.Result { IsFailure: true })
            {
                await transaction.RollbackAsync(cancellationToken);
                ChangeTracker.Clear(); // nada do que foi alterado em memória pode vazar para um próximo SaveChanges
                return result;
            }

            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            ChangeTracker.Clear();
            throw;
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // IDs fortemente tipados viram uuid; enums viram texto legível.
        configurationBuilder.Properties<TenantId>().HaveConversion<TenantIdConverter>();
        configurationBuilder.Properties<StaffUserId>().HaveConversion<StaffUserIdConverter>();
        configurationBuilder.Properties<CustomerId>().HaveConversion<CustomerIdConverter>();
        configurationBuilder.Properties<ProductId>().HaveConversion<ProductIdConverter>();
        configurationBuilder.Properties<CategoryId>().HaveConversion<CategoryIdConverter>();
        configurationBuilder.Properties<CollectionId>().HaveConversion<CollectionIdConverter>();
        configurationBuilder.Properties<VariantId>().HaveConversion<VariantIdConverter>().HaveMaxLength(28);
        configurationBuilder.Properties<OrderId>().HaveConversion<OrderIdConverter>();
        configurationBuilder.Properties<Email>().HaveConversion<EmailConverter>().HaveMaxLength(Email.MaxLength);
        configurationBuilder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(FlorunaDbContext).Assembly);

        foreach (var clrType in modelBuilder.Model.GetEntityTypes().Select(e => e.ClrType).ToList())
        {
            if (typeof(IAggregateRoot).IsAssignableFrom(clrType))
            {
                // Eventos de domínio são estado em memória, não coluna.
                modelBuilder.Entity(clrType).Ignore(nameof(IAggregateRoot.DomainEvents));
            }

            if (typeof(ITenantOwned).IsAssignableFrom(clrType))
            {
                ApplyTenantFilterMethod.MakeGenericMethod(clrType).Invoke(this, [modelBuilder]);
            }
        }
    }

    private static readonly MethodInfo ApplyTenantFilterMethod =
        typeof(FlorunaDbContext).GetMethod(nameof(ApplyTenantFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

    /// <summary>
    /// Filtro global: toda consulta a uma entidade de loja ganha
    /// <c>WHERE tenant_id = @tenant</c> automaticamente. Equivale ao
    /// <c>tenant-scope.plugin.ts</c> do Nest. Escape consciente:
    /// <c>IgnoreQueryFilters()</c> (só em código de plataforma).
    /// </summary>
    private void ApplyTenantFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class, ITenantOwned
    {
        // Índices de cada entidade começam por tenant_id (ver as configurações):
        // um índice só de tenant_id seria redundante.
        modelBuilder.Entity<TEntity>().HasQueryFilter(entity => entity.TenantId == CurrentTenantId);
    }
}
