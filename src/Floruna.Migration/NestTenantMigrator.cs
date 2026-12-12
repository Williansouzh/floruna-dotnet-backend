using System.Security.Cryptography;
using System.Text;
using Floruna.Application.Abstractions;
using Floruna.Application.Payments;
using Floruna.Domain.Catalog;
using Floruna.Domain.Customers;
using Floruna.Domain.Delivery;
using Floruna.Domain.Fulfillments;
using Floruna.Domain.Identity;
using Floruna.Domain.Inventory;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Ordering;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;
using Floruna.Domain.Pos;
using Floruna.Domain.Promotions;
using Floruna.Domain.Settings;
using Floruna.Domain.Storefront;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Floruna.Migration;

/// <param name="TenantSlug">Loja a migrar (a unidade de corte é a LOJA, ver ADR 0016).</param>
/// <param name="DryRun">Faz tudo e desfaz no fim: ensaio com relatório, sem gravar nada.</param>
/// <param name="Replace">Apaga a loja no PostgreSQL antes (re-ensaio). Sem isso, loja já existente é recusada.</param>
/// <param name="Force">Migra mesmo com dados em módulos que este ETL não importa (eles ficam para trás).</param>
/// <param name="NestSettingsKey">SETTINGS_ENCRYPTION_KEY do Nest (base64 de 32 bytes), para trazer o token do gateway.</param>
public sealed record MigrationRequest(string TenantSlug, bool DryRun = false, bool Replace = false, bool Force = false, byte[]? NestSettingsKey = null);

public sealed class MigrationReport
{
    public string Tenant { get; set; } = string.Empty;

    public Guid TenantId { get; set; }

    public bool Committed { get; set; }

    public bool DryRun { get; set; }

    public SortedDictionary<string, int> Imported { get; } = new(StringComparer.Ordinal);

    public List<string> Blockers { get; } = [];

    public List<string> Warnings { get; } = [];

    /// <summary>Registros que NÃO passaram nas regras atuais do domínio (dado que ficaria para trás).</summary>
    public List<string> Rejected { get; } = [];

    internal HashSet<ObjectId> RejectedProducts { get; } = [];

    internal HashSet<ObjectId> RejectedOrders { get; } = [];

    /// <summary>Conferência origem x destino (contagens e somas). Toda linha precisa bater.</summary>
    public List<(string Check, long Source, long Target)> Reconciliation { get; } = [];

    public bool Reconciled => Reconciliation.All(r => r.Source == r.Target);

    internal void Count(string what) => Imported[what] = Imported.GetValueOrDefault(what) + 1;
}

/// <summary>
/// ETL de UMA loja: Mongo do Nest → PostgreSQL da API .NET, numa transação. Ordem de dependência:
/// loja → equipe → clientes → catálogo → estoque (saldo de abertura com os lotes, FEFO preservado) → cupons →
/// zonas → pagamento e configuração da loja → cobrança e storage → pedidos (histórico + intenção de pagamento dos pagos). No fim, CONFERE origem x destino;
/// se algo não bater, desfaz tudo.
/// </summary>
public sealed class NestTenantMigrator(IMongoDatabase mongo, FlorunaDbContext db, TenantContext tenantContext, ISecretProtector secrets, TimeProvider clock)
{
    /// <summary>Coleções com DADO OPERACIONAL de módulos que este ETL não importa: perder isso é perder dado do lojista.</summary>
    private static readonly IReadOnlyDictionary<string, string> BlockingCollections = new Dictionary<string, string>
    {
        ["substitutionproposals"] = "propostas de substituição",
        ["reviews"] = "avaliações",
        ["assemblyjobs"] = "fila de montagem",
        ["compositiontemplates"] = "composições",
        ["goodsreceipts"] = "financeiro (entradas de mercadoria)",
        ["flowersubscriptions"] = "assinaturas de flores",
        ["customerreminders"] = "CRM (lembretes)",
    };

    /// <summary>Configuração que pode existir com valores padrão: aviso, não bloqueio.</summary>
    private static readonly IReadOnlyDictionary<string, string> WarningCollections = new Dictionary<string, string>
    {
        ["substitutionpolicies"] = "política de substituição",
        ["fiscalprofiles"] = "perfil fiscal",
        ["whatsappconfigs"] = "WhatsApp",
        ["financialcategories"] = "categorias financeiras",
        ["deliverycapacityrules"] = "regras de capacidade de entrega",
    };

    public async Task<MigrationReport> MigrateAsync(MigrationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var report = new MigrationReport { Tenant = request.TenantSlug, DryRun = request.DryRun };
        var source = await Collection("tenants").Find(new BsonDocument("slug", request.TenantSlug)).FirstOrDefaultAsync(ct);
        if (source is null)
        {
            report.Blockers.Add($"Loja \"{request.TenantSlug}\" não existe no Mongo.");
            return report;
        }

        var legacyTenant = source.Id();
        var tenantId = new TenantId(LegacyIds.For("tenant", legacyTenant));
        report.TenantId = tenantId.Value;
        await CheckEligibilityAsync(legacyTenant, request, report, ct);
        // No ensaio, bloqueio de elegibilidade NÃO interrompe: o ensaio importa tudo (e desfaz) para mostrar
        // de uma vez o que mais daria errado (recusas, conferência). No corte de verdade, para aqui.
        if (report.Blockers.Count > 0 && !request.DryRun)
        {
            return report;
        }

        var exists = await db.Tenants.AnyAsync(t => t.Id == tenantId, ct);
        if (exists && !request.Replace)
        {
            report.Blockers.Add("A loja já existe no PostgreSQL. Use --replace para refazer (re-ensaio).");
            return report;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (exists)
        {
            await DeleteTenantAsync(tenantId, ct);
        }

        var now = clock.GetUtcNow();
        var tenant = ImportTenant(source, tenantId, report);
        // Código de indicação é único NA PLATAFORMA: se o do Nest já existe aqui (outra loja), fica o gerado.
        if (await db.Tenants.AnyAsync(t => t.ReferralCode == tenant.ReferralCode && t.Id != tenantId, ct))
        {
            report.Warnings.Add($"Código de indicação {tenant.ReferralCode} já existe na plataforma nova: a loja recebeu outro.");
            Restore.Set(tenant, nameof(Tenant.ReferralCode), Tenant.Create(tenant.Name, tenant.Slug.Value, now).Value.ReferralCode);
        }

        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        using (tenantContext.Enter(new ResolvedTenant(tenantId, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(now), tenant.TimeZone)))
        {
            var filter = new BsonDocument("tenantId", legacyTenant);
            await ImportStaffAsync(filter, tenantId, report, ct);
            var customers = await ImportCustomersAsync(filter, tenantId, report, ct);
            await ImportCatalogAsync(filter, tenantId, report, ct);
            await ImportCouponsAndZonesAsync(filter, tenantId, report, ct);
            await ImportStorefrontAsync(filter, tenantId, report, ct);
            await ImportWorkshopsAsync(filter, tenantId, report, ct);
            await ImportCustomOrdersAsync(filter, tenantId, report, ct);
            await ImportPaymentSettingsAsync(filter, legacyTenant, tenantId, request.NestSettingsKey, report, ct);
            await ImportBillingAndStorageAsync(filter, tenantId, report, ct);
            await ImportCashSessionsAsync(filter, tenantId, report, ct);
            await ImportLoyaltyProgramAsync(filter, tenantId, report, ct);
            await ImportLoyaltyAccountsAsync(filter, tenantId, report, ct);
            await ImportOrdersAsync(filter, tenantId, customers, report, ct);
            await ImportFulfillmentsAsync(filter, tenantId, report, ct);
            ClearDomainEvents(); // histórico importado não dispara e-mail, cashback nem nada
            await db.SaveChangesAsync(ct);
            await ReconcileAsync(filter, report, ct);
        }

        // Registro recusado pelas regras de hoje = dado que ficaria para trás. Sem --force, não grava nada:
        // a pessoa corrige na origem (ou aceita a perda conscientemente) e roda de novo.
        if (report.Rejected.Count > 0 && !request.Force)
        {
            report.Blockers.Add($"{report.Rejected.Count} registro(s) recusado(s) pelas regras atuais (ver lista). Corrija na origem ou use --force.");
            await transaction.RollbackAsync(ct);
            return report;
        }

        if (!report.Reconciled)
        {
            report.Blockers.Add("A conferência origem x destino não bateu: nada foi gravado.");
            await transaction.RollbackAsync(ct);
            return report;
        }

        if (request.DryRun)
        {
            await transaction.RollbackAsync(ct);
            report.Warnings.Add("Ensaio (--dry-run): tudo foi processado e desfeito.");
            return report;
        }

        await transaction.CommitAsync(ct);
        report.Committed = true;
        return report;
    }

    // ── Elegibilidade ──

    private async Task CheckEligibilityAsync(ObjectId tenant, MigrationRequest request, MigrationReport report, CancellationToken ct)
    {
        var filter = new BsonDocument("tenantId", tenant);
        // Pedido pendente tem estoque "em trânsito" entre os dois sistemas: espere pagar ou abandonar (3 h).
        var pending = await Collection("orders").CountDocumentsAsync(With(filter, new BsonDocument("status", "pendente")), cancellationToken: ct);
        if (pending > 0)
        {
            // O Nest nunca cancela sozinho, e o pendente já debitou o estoque: cancelar AQUI exigiria devolver as
            // unidades por conta própria. Quem decide é o lojista, no painel antigo (que devolve o estoque certo).
            var stale = await Collection("orders").CountDocumentsAsync(
                With(filter, new BsonDocument { ["status"] = "pendente", ["createdAt"] = new BsonDocument("$lt", clock.GetUtcNow().AddDays(-1).UtcDateTime) }), cancellationToken: ct);
            report.Blockers.Add(stale > 0
                ? $"{pending} pedido(s) pendente(s), {stale} deles com mais de 24 h: cancele os abandonados no painel atual (o estoque volta) e aguarde os recentes pagarem antes do corte."
                : $"{pending} pedido(s) pendente(s): aguarde pagarem ou serem abandonados antes do corte.");
        }

        foreach (var (collection, what) in BlockingCollections)
        {
            var count = await Collection(collection).CountDocumentsAsync(filter, cancellationToken: ct);
            if (count > 0)
            {
                var message = $"{count} registro(s) de {what} ({collection}): este ETL ainda não importa esse módulo.";
                (request.Force ? report.Warnings : report.Blockers).Add(request.Force ? $"FICA PARA TRÁS: {message}" : message);
            }
        }

        foreach (var (collection, what) in WarningCollections)
        {
            if (await Collection(collection).CountDocumentsAsync(filter, cancellationToken: ct) > 0)
            {
                report.Warnings.Add($"Configuração de {what} ({collection}) não é migrada: reconfigure no painel novo.");
            }
        }
    }

    // ── Loja, equipe, clientes ──

    private Tenant ImportTenant(BsonDocument d, TenantId id, MigrationReport report)
    {
        var created = d.Date("createdAt") ?? clock.GetUtcNow();
        var tenant = Tenant.Create(d.Str("name"), d.Str("slug"), created).Value;
        Restore.Set(tenant, "Id", id);
        Restore.Set(tenant, nameof(Tenant.Status), d.Str("status") == "suspended" ? TenantStatus.Suspended : TenantStatus.Active);
        Restore.Set(tenant, nameof(Tenant.Plan), d.Str("plan") switch
        {
            "essential" => TenantPlan.Essential,
            "pro" => TenantPlan.Pro,
            "complete" => TenantPlan.Complete,
            _ => TenantPlan.Free,
        });
        Restore.Set(tenant, nameof(Tenant.TrialEndsAt), d.Date("trialEndsAt"));
        Restore.Set(tenant, nameof(Tenant.PastDueSince), d.Date("pastDueSince"));
        Restore.Set(tenant, nameof(Tenant.ReferralCode), d.Str("referralCode", tenant.ReferralCode));
        Restore.Set(tenant, nameof(Tenant.Currency), d.Str("currency", "BRL"));
        Restore.Set(tenant, nameof(Tenant.TimeZone), d.Str("timeZone", "America/Sao_Paulo"));
        Restore.Set(tenant, nameof(Tenant.Locale), d.Str("defaultLocale", "pt-BR"));
        if (d.NStr("customDomain") is { } domain)
        {
            Restore.Set(tenant, nameof(Tenant.CustomDomain), domain.ToLowerInvariant());
            Restore.Set(tenant, nameof(Tenant.CustomDomainVerified), d.Str("customDomainStatus") == "verified");
            Restore.Set(tenant, nameof(Tenant.CustomDomainVerifiedAt), d.Date("customDomainVerifiedAt"));
            Restore.Set(tenant, nameof(Tenant.CustomDomainToken), d.NStr("customDomainToken"));
        }

        // Publicação e onboarding: sem isto a loja migrada nasceria em rascunho (vitrine "em preparação").
        Restore.Set(tenant, nameof(Tenant.OnboardingCompleted), d.Bool("onboardingCompleted"));
        Restore.Set(tenant, nameof(Tenant.GoLiveAt), d.Date("goLiveAt"));
        if (d.Doc("profile") is { } profile)
        {
            Restore.Set(tenant, nameof(Tenant.Profile), new StoreProfile(
                profile.NStr("personality"), [.. profile.Strings("occasions")], profile.NStr("goal"), profile.Str("region")));
        }

        tenant.SetSupportedLocales(d.Strings("supportedLocales").Where(StoreLocales.All.Contains));

        // Assinatura na conta da plataforma: o webhook de cobrança acha a loja pelo id do preapproval.
        Restore.Set(tenant, nameof(Tenant.PlanActivatedAt), d.Date("planActivatedAt"));
        Restore.Set(tenant, nameof(Tenant.SubscriptionId), d.NStr("mpPreapprovalId"));
        Restore.Set(tenant, nameof(Tenant.PendingPlan), d.NStr("pendingPlan") switch
        {
            "essential" => TenantPlan.Essential,
            "pro" => TenantPlan.Pro,
            "complete" => TenantPlan.Complete,
            _ => (TenantPlan?)null,
        });
        Restore.Set(tenant, nameof(Tenant.DunningNoticesSent), d.Int("dunningNoticesSent"));
        if (d.Oid("referredByTenantId") is { } referrer)
        {
            Restore.Set(tenant, nameof(Tenant.ReferredByTenantId), (TenantId?)new TenantId(LegacyIds.For("tenant", referrer)));
        }

        // Cortesia de outro plano (ex.: Completo para cliente parceira) continua valendo até o fim do teste.
        var trialPlan = d.Str("trialPlan") switch { "essential" => TenantPlan.Essential, "complete" => TenantPlan.Complete, _ => TenantPlan.Pro };
        Restore.Set(tenant, nameof(Tenant.TrialPlan), trialPlan);
        if (trialPlan != TenantPlan.Pro && d.Date("trialEndsAt") > clock.GetUtcNow())
        {
            report.Warnings.Add($"Cortesia do plano {trialPlan} preservada até {d.Date("trialEndsAt"):yyyy-MM-dd} (UTC); depois a loja volta ao Grátis.");
        }

        tenant.ClearDomainEvents();
        report.Count("lojas");
        return tenant;
    }

    private async Task ImportStaffAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("adminusers").Find(filter).ToListAsync(ct))
        {
            var email = Email.Create(d.Str("email"));
            // O hash BCrypt do Nest (bcryptjs) vale aqui: a senha continua a mesma (ADR 0002).
            var created = email.IsSuccess ? StaffUser.Create(tenantId, d.Str("name"), email.Value, d.Str("passwordHash"), d.Str("role"), d.Date("createdAt") ?? clock.GetUtcNow()) : email.Error;
            if (Skip(created, $"usuário {d.Str("email")}", report))
            {
                continue;
            }

            Restore.Set(created.Value, "Id", new StaffUserId(LegacyIds.For("adminuser", d.Id())));
            db.StaffUsers.Add(created.Value);
            report.Count("equipe");
        }
    }

    private async Task<Dictionary<ObjectId, Guid>> ImportCustomersAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var ids = new Dictionary<ObjectId, Guid>();
        foreach (var d in await Collection("customers").Find(filter).ToListAsync(ct))
        {
            var email = Email.Create(d.Str("email"));
            var created = email.IsSuccess ? Customer.Register(tenantId, d.Str("name"), email.Value, d.Str("passwordHash"), d.NStr("phone"), d.Date("createdAt") ?? clock.GetUtcNow()) : email.Error;
            if (Skip(created, $"cliente {d.Str("email")}", report))
            {
                continue;
            }

            var id = LegacyIds.For("customer", d.Id());
            Restore.Set(created.Value, "Id", new CustomerId(id));
            created.Value.ClearDomainEvents();
            db.Customers.Add(created.Value);
            ids[d.Id()] = id;
            report.Count("clientes");
        }

        return ids;
    }

    // ── Catálogo e estoque ──

    private async Task ImportCatalogAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("categories").Find(filter).ToListAsync(ct))
        {
            var created = Category.Create(tenantId, d.Str("name"), d.NStr("slug"), d.NStr("description"), d.Bool("isActive", true));
            if (!Skip(created, $"categoria {d.Str("name")}", report))
            {
                Restore.Set(created.Value, "Id", new CategoryId(LegacyIds.For("category", d.Id())));
                db.Categories.Add(created.Value);
                report.Count("categorias");
            }
        }

        var lotsByProduct = (await Collection("stocklots").Find(With(filter, new BsonDocument("quantity", new BsonDocument("$gt", 0)))).ToListAsync(ct))
            .Where(l => l.Oid("productId") is not null)
            .GroupBy(l => l.Oid("productId")!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var d in await Collection("products").Find(filter).ToListAsync(ct))
        {
            var draft = new ProductDraft(
                d.Str("name"), d.NStr("slug"), d.Str("shortDescription"), d.Str("description"), ParseCategory(d.Str("category")),
                [.. d.Strings("categoryIds").Concat(CategoryIds(d)).Distinct().Select(oid => new CategoryId(LegacyIds.For("category", oid)))],
                d.Long("price"), d.NLong("discountPrice"), d.NLong("cost"), [.. d.Strings("images")], d.Int("lowStockThreshold", 5),
                d.Bool("isActive", true), d.Bool("isFeatured"), d.NStr("sku"), d.NStr("barcode"),
                [.. d.Docs("variants").Select(v => new VariantDraft(VariantIdFor(d, v, report), v.NStr("sku"), v.Str("label"), v.Long("price"), v.Bool("isActive", true)))],
                [.. d.Docs("videos").Select(v => new ProductVideo(v.Str("url"), v.Str("posterUrl"), (int)Math.Round(v.Double("durationSec") * 1000)))],
                new ProductFiscal(d.Str("ncm"), d.Str("cest"), d.Str("origem"), d.Str("cfop"), d.Str("csosn"), d.Str("cst"), d.Str("unidade", "UN")));
            var created = Product.Create(tenantId, draft, d.Date("createdAt") ?? clock.GetUtcNow());
            if (Skip(created, $"produto {d.Str("name")}", report))
            {
                report.RejectedProducts.Add(d.Id());
                continue;
            }

            var product = created.Value;
            var productId = new ProductId(LegacyIds.For("product", d.Id()));
            Restore.Set(product, "Id", productId);
            Restore.Set(product, nameof(Product.UpdatedAt), d.Date("updatedAt") ?? product.UpdatedAt);
            product.ClearDomainEvents();
            db.Products.Add(product);
            report.Count("produtos");
            ImportStock(productId, tenantId, product.Name, d.Int("stock"), d.NLong("cost"), lotsByProduct.GetValueOrDefault(d.Id(), []), report);
        }

        foreach (var d in await Collection("collections").Find(filter).ToListAsync(ct))
        {
            var created = Domain.Catalog.Collection.Create(tenantId, d.Str("name"), d.NStr("slug"), d.NStr("description"), d.Bool("isActive", true), d.Date("startsAt"), d.Date("endsAt"));
            if (Skip(created, $"coleção {d.Str("name")}", report))
            {
                continue;
            }

            Restore.Set(created.Value, "Id", new CollectionId(LegacyIds.For("collection", d.Id())));
            var memberships = (await Collection("collectionproducts").Find(With(filter, new BsonDocument("collectionId", d.Id()))).ToListAsync(ct))
                .OrderBy(m => m.Int("position")).ToList();
            var members = memberships.Where(m => m.Oid("productId") is { } p && !report.RejectedProducts.Contains(p))
                .Select(m => new ProductId(LegacyIds.For("product", m.Oid("productId")!.Value))).ToList();
            if (members.Count < memberships.Count)
            {
                report.Warnings.Add($"Coleção {d.Str("name")}: {memberships.Count - members.Count} produto(s) recusado(s) ficaram de fora.");
            }

            created.Value.ReplaceProducts(members);
            db.Collections.Add(created.Value);
            report.Count("coleções");
        }
    }

    /// <summary>
    /// Saldo de abertura. A verdade do saldo é <c>product.stock</c> (o que o Nest vendia); os LOTES vêm de
    /// <c>stocklots</c> com validade e custo, para o FEFO continuar valendo. Se os lotes somam mais que o saldo,
    /// ficam os de validade mais LONGA (os que vencem antes já teriam saído pelo FEFO); se somam menos, a
    /// diferença vira um lote de abertura sem validade.
    /// </summary>
    private void ImportStock(ProductId productId, TenantId tenantId, string name, int onHand, long? cost, List<BsonDocument> lots, MigrationReport report)
    {
        var item = StockItem.Open(productId, tenantId);
        db.StockItems.Add(item);
        var now = clock.GetUtcNow();
        var remaining = Math.Max(0, onHand);
        var ordered = lots.OrderByDescending(l => l.Date("expiresAt") ?? DateTimeOffset.MaxValue).ToList();
        if (ordered.Sum(l => l.Long("quantity")) > remaining)
        {
            report.Warnings.Add($"{name}: lotes somam mais que o saldo ({ordered.Sum(l => l.Long("quantity"))} > {onHand}); mantidos os de validade mais longa.");
        }

        foreach (var lot in ordered)
        {
            var quantity = (int)Math.Min(lot.Long("quantity"), remaining);
            if (quantity <= 0)
            {
                break;
            }

            Receive(item, tenantId, productId, name, quantity, lot.Date("expiresAt"), lot.NLong("cost") ?? cost, $"import:lot:{lot.Id()}", now);
            remaining -= quantity;
        }

        if (remaining > 0)
        {
            Receive(item, tenantId, productId, name, remaining, null, cost, $"import:opening:{productId}", now);
        }

        report.Count("estoques");
    }

    private void Receive(StockItem item, TenantId tenantId, ProductId productId, string name, int quantity, DateTimeOffset? expiresAt, long? cost, string key, DateTimeOffset now)
    {
        var change = item.Receive(quantity, expiresAt, cost, "Saldo migrado do sistema anterior", "migracao", now, StockMovementType.OpeningBalance);
        db.StockMovements.Add(StockMovement.Record(tenantId, productId, name, change, "Saldo migrado do sistema anterior", "migracao", now, null, key));
    }

    // ── Cupons, zonas, pagamento ──

    private async Task ImportCouponsAndZonesAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("coupons").Find(filter).ToListAsync(ct))
        {
            var type = d.Str("type") switch { "fixed" => CouponType.Fixed, "free_shipping" => CouponType.FreeShipping, _ => CouponType.Percent };
            var created = Coupon.Create(tenantId, new CouponSpec(d.Str("code"), type, d.Long("value"), d.Long("minOrder"), d.NLong("maxUses") is { } max ? (int)max : null,
                d.NLong("perCustomerLimit") is { } per ? (int)per : null, d.Date("expiresAt"), d.NStr("targetEmail"), d.Bool("isActive", true)), d.Date("createdAt") ?? clock.GetUtcNow());
            if (!Skip(created, $"cupom {d.Str("code")}", report))
            {
                Restore.Set(created.Value, "Id", LegacyIds.For("coupon", d.Id()));
                Restore.Set(created.Value, nameof(Coupon.UsedCount), d.Int("usedCount"));
                Restore.Set(created.Value, nameof(Coupon.RuleType), d.Str("ruleType", Coupon.ManualRule));
                Restore.Set(created.Value, nameof(Coupon.AutoGenerated), d.Bool("autoGenerated", false));
                db.Coupons.Add(created.Value);
                report.Count("cupons");
            }
        }

        foreach (var d in await Collection("deliveryzones").Find(filter).ToListAsync(ct))
        {
            var created = DeliveryZone.Create(tenantId, d.Str("name"), Zip(d.Long("zipStart")), Zip(d.Long("zipEnd")), d.Long("fee"), d.Bool("isActive", true));
            if (!Skip(created, $"zona {d.Str("name")}", report))
            {
                Restore.Set(created.Value, "Id", LegacyIds.For("deliveryzone", d.Id()));
                db.DeliveryZones.Add(created.Value);
                report.Count("zonas de entrega");
            }
        }
    }

    /// <summary>
    /// Pontos de retirada e campanhas da vitrine. Produto da campanha que foi recusado (ou id fora do formato
    /// ObjectId) sai da lista curada com aviso: a campanha continua, só sem aquele item.
    /// </summary>
    private async Task ImportStorefrontAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("pickuppoints").Find(filter).ToListAsync(ct))
        {
            var point = new PickupPoint(tenantId, new PickupPointSpec(
                d.Str("name"), d.Str("street"), d.Str("number"), d.Str("complement"), d.Str("neighborhood"), d.Str("city"), d.Str("state"),
                d.Str("zipCode"), d.Str("hours"), d.Bool("isActive", true)), d.Date("createdAt") ?? clock.GetUtcNow());
            Restore.Set(point, "Id", LegacyIds.For("pickuppoint", d.Id()));
            Restore.Set(point, nameof(PickupPoint.UpdatedAt), d.Date("updatedAt") ?? point.UpdatedAt);
            db.PickupPoints.Add(point);
            report.Count("pontos de retirada");
        }

        foreach (var d in await Collection("campaigns").Find(filter).ToListAsync(ct))
        {
            var legacyProducts = d.Strings("productIds").ToList();
            var products = legacyProducts
                .Where(id => ObjectId.TryParse(id, out var oid) && !report.RejectedProducts.Contains(oid))
                .Select(id => LegacyIds.For("product", id)).ToList();
            if (products.Count < legacyProducts.Count)
            {
                report.Warnings.Add($"Campanha {d.Str("name")}: {legacyProducts.Count - products.Count} produto(s) inválido(s) ou recusado(s) ficaram de fora.");
            }

            var now = clock.GetUtcNow();
            var created = Campaign.Create(tenantId, new CampaignSpec(
                d.Str("name"), d.NStr("slug"), d.Bool("published"), d.Date("startsAt") ?? now, d.Date("endsAt") ?? now,
                d.Str("heroTitle"), d.Str("heroSubtitle"), d.Str("heroImage"), d.Str("ctaLabel"), d.Str("ctaHref"), d.Str("accentColor"),
                d.Str("announcementText"), d.Bool("showCountdown"), d.Str("collectionTitle"), products), d.Date("createdAt") ?? now);
            if (Skip(created, $"campanha {d.Str("name")}", report))
            {
                continue;
            }

            Restore.Set(created.Value, "Id", LegacyIds.For("campaign", d.Id()));
            Restore.Set(created.Value, nameof(Campaign.UpdatedAt), d.Date("updatedAt") ?? created.Value.UpdatedAt);
            db.Campaigns.Add(created.Value);
            report.Count("campanhas");
        }
    }

    /// <summary>
    /// Oficinas (<c>events</c>) e inscrições. O contador <c>registered</c> do Nest é a verdade das vagas ocupadas
    /// (o Nest incrementava junto com a inscrição); acima da capacidade, o CHECK da tabela recusaria: vira recusa.
    /// </summary>
    private async Task ImportWorkshopsAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var imported = new HashSet<ObjectId>();
        foreach (var d in await Collection("events").Find(filter).ToListAsync(ct))
        {
            var created = Domain.Workshops.Workshop.Create(tenantId, new Domain.Workshops.WorkshopSpec(
                d.Str("title"), d.NStr("slug"), d.Str("shortDescription"), d.Str("description"), d.Str("date"), d.Str("location"), d.Str("image"),
                d.Long("price"), d.Int("capacity"), d.Bool("isActive", true)), d.Date("createdAt") ?? clock.GetUtcNow());
            if (Skip(created, $"oficina {d.Str("title")}", report))
            {
                continue;
            }

            var registered = d.Int("registered");
            if (registered > created.Value.Capacity)
            {
                report.Rejected.Add($"oficina {d.Str("title")}: {registered} inscritos acima da capacidade ({created.Value.Capacity}).");
                continue;
            }

            Restore.Set(created.Value, "Id", LegacyIds.For("event", d.Id()));
            Restore.Set(created.Value, nameof(Domain.Workshops.Workshop.Registered), Math.Max(0, registered));
            Restore.Set(created.Value, nameof(Domain.Workshops.Workshop.UpdatedAt), d.Date("updatedAt") ?? created.Value.UpdatedAt);
            db.Workshops.Add(created.Value);
            imported.Add(d.Id());
            report.Count("oficinas");
        }

        foreach (var d in await Collection("registrations").Find(filter).ToListAsync(ct))
        {
            if (d.Oid("eventId") is not { } eventId || !imported.Contains(eventId))
            {
                report.Rejected.Add($"inscrição de {d.Str("name")}: a oficina não existe ou foi recusada.");
                continue;
            }

            var registration = new Domain.Workshops.WorkshopRegistration(
                tenantId, LegacyIds.For("event", eventId), d.Str("name"), d.Str("phone"), d.NStr("email"), d.Date("createdAt") ?? clock.GetUtcNow());
            Restore.Set(registration, "Id", LegacyIds.For("registration", d.Id()));
            db.WorkshopRegistrations.Add(registration);
            report.Count("inscrições em oficinas");
        }
    }

    /// <summary>
    /// Pedidos personalizados e seus orçamentos versionados. O hash do token de resposta é o mesmo nos dois
    /// sistemas (SHA-256 em hex), então o link já enviado ao cliente continua respondendo o orçamento.
    /// </summary>
    private async Task ImportCustomOrdersAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var requests = new HashSet<ObjectId>();
        foreach (var d in await Collection("custom_order_requests").Find(filter).ToListAsync(ct))
        {
            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var request = Domain.CustomOrders.CustomOrderRequest.Submit(tenantId, new Domain.CustomOrders.CustomOrderSpec(
                d.Str("customerName"), d.Str("customerPhone"), d.NStr("customerEmail"), d.NStr("occasion"), d.Str("containerType"), d.Str("size"),
                [.. d.Strings("colorPalette")], [.. d.Strings("flowerPreferences")], d.NStr("ribbon"), d.NStr("cardMessage"),
                d.NStr("budgetRange"), d.Date("desiredDate"), d.NStr("notes")), created);
            Restore.Set(request, "Id", LegacyIds.For("customorder", d.Id()));
            Restore.Set(request, nameof(Domain.CustomOrders.CustomOrderRequest.Status), d.Str("status", "pending"));
            Restore.Set(request, nameof(Domain.CustomOrders.CustomOrderRequest.QuotedPrice), d.NLong("quotedPrice"));
            Restore.Set(request, nameof(Domain.CustomOrders.CustomOrderRequest.AdminNotes), d.Str("adminNotes"));
            Restore.Set(request, nameof(Domain.CustomOrders.CustomOrderRequest.UpdatedAt), d.Date("updatedAt") ?? created);
            db.CustomOrderRequests.Add(request);
            requests.Add(d.Id());
            report.Count("pedidos personalizados");
        }

        foreach (var d in await Collection("customquotes").Find(filter).ToListAsync(ct))
        {
            if (d.Oid("requestId") is not { } requestId || !requests.Contains(requestId))
            {
                report.Rejected.Add($"orçamento {d.Id()}: a solicitação de origem não existe.");
                continue;
            }

            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var lines = d.Docs("lines").Select(l => new Domain.CustomOrders.QuoteLine(l.Str("description"), l.Int("quantity"), l.Long("unitPrice"))).ToList();
            // Rascunho sem itens existe no Nest; a fábrica de hoje exige um item: cria com um e esvazia (é fato passado).
            var draft = Domain.CustomOrders.CustomQuote.Draft(
                tenantId, LegacyIds.For("customorder", requestId), d.Int("version", 1), lines.Count > 0 ? lines : [new("-", 1, 0)], d.NStr("notes"), created);
            if (Skip(draft, $"orçamento {d.Id()}", report))
            {
                continue;
            }

            var quote = draft.Value;
            if (lines.Count == 0)
            {
                Restore.Get<List<Domain.CustomOrders.QuoteLine>>(quote, "_lines").Clear();
            }

            if (!Enum.TryParse<Domain.CustomOrders.QuoteState>(d.Str("state", "draft"), ignoreCase: true, out var state))
            {
                report.Rejected.Add($"orçamento {d.Id()}: estado desconhecido \"{d.Str("state")}\".");
                continue;
            }

            Restore.Set(quote, "Id", LegacyIds.For("customquote", d.Id()));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.Total), d.Long("total"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.State), state);
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.ValidUntil), d.Date("validUntil"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.ResponseTokenHash), d.Str("responseTokenHash"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.PublishedAt), d.Date("publishedAt"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.DecidedAt), d.Date("decidedAt"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.DecisionReason), d.Str("decisionReason"));
            Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.UpdatedAt), d.Date("updatedAt") ?? created);
            if (d.Oid("convertedOrderId") is { } orderId)
            {
                Restore.Set(quote, nameof(Domain.CustomOrders.CustomQuote.ConvertedOrderId), (Guid?)LegacyIds.For("order", orderId));
            }

            db.CustomQuotes.Add(quote);
            report.Count("orçamentos");
        }
    }

    /// <summary>
    /// Execução dos pedidos (expedição), tarefas de última milha e o histórico de transições. Ids do Nest viram os
    /// ids determinísticos daqui (pedido, produto, execução), inclusive dentro do histórico, para a linha do tempo
    /// continuar apontando para o registro certo. Pedido recusado leva junto a execução dele (recusa, não sumiço).
    /// </summary>
    private async Task ImportFulfillmentsAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var fulfillments = new HashSet<ObjectId>();
        foreach (var d in await Collection("fulfillments").Find(filter).ToListAsync(ct))
        {
            if (d.Oid("orderId") is not { } orderId || report.RejectedOrders.Contains(orderId))
            {
                report.Rejected.Add($"execução {d.Id()}: o pedido não existe ou foi recusado.");
                continue;
            }

            var method = d.Str("method");
            var state = d.Str("state", FulfillmentStates.Unassigned);
            if (!FulfillmentMethods.All.Contains(method) || !FulfillmentStates.All.Contains(state))
            {
                report.Rejected.Add($"execução {d.Id()}: método \"{method}\" ou estado \"{state}\" desconhecido.");
                continue;
            }

            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var promise = d.Doc("promise") is { } p ? new FulfillmentPromise(p.NStr("date"), p.NStr("window"), p.NStr("zoneName"), p.Long("fee")) : null;
            var fulfillment = Fulfillment.CreateForOrder(
                tenantId, LegacyIds.For("order", orderId), method,
                d.Docs("lines").Select(l => new FulfillmentLine(LegacyProductRef(l.Str("productId")), l.Str("name"), l.Int("quantity"))), promise, created);
            Restore.Set(fulfillment, "Id", LegacyIds.For("fulfillment", d.Id()));
            Restore.Set(fulfillment, nameof(Fulfillment.State), state);
            Restore.Set(fulfillment, nameof(Fulfillment.Version), d.Int("version"));
            Restore.Set(fulfillment, nameof(Fulfillment.ScheduledFor), d.Date("scheduledFor"));
            Restore.Set(fulfillment, nameof(Fulfillment.DispatchedAt), d.Date("dispatchedAt"));
            Restore.Set(fulfillment, nameof(Fulfillment.DeliveredAt), d.Date("deliveredAt"));
            Restore.Set(fulfillment, nameof(Fulfillment.FailureReason), d.Str("failureReason"));
            Restore.Set(fulfillment, nameof(Fulfillment.UpdatedAt), d.Date("updatedAt") ?? created);
            db.Fulfillments.Add(fulfillment);
            fulfillments.Add(d.Id());
            report.Count("execuções (expedição)");
        }

        foreach (var d in await Collection("deliverytasks").Find(filter).ToListAsync(ct))
        {
            if (d.Oid("fulfillmentId") is not { } fulfillmentId || !fulfillments.Contains(fulfillmentId) || d.Oid("orderId") is not { } orderId)
            {
                report.Rejected.Add($"tarefa de entrega {d.Id()}: a execução não existe ou foi recusada.");
                continue;
            }

            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var task = (DeliveryTask)Activator.CreateInstance(typeof(DeliveryTask), nonPublic: true)!;
            Restore.Set(task, "Id", LegacyIds.For("deliverytask", d.Id()));
            Restore.Set(task, nameof(DeliveryTask.TenantId), tenantId);
            Restore.Set(task, nameof(DeliveryTask.FulfillmentId), LegacyIds.For("fulfillment", fulfillmentId));
            Restore.Set(task, nameof(DeliveryTask.OrderId), LegacyIds.For("order", orderId));
            Restore.Set(task, nameof(DeliveryTask.State), d.Str("state", DeliveryTaskStates.Open));
            Restore.Set(task, nameof(DeliveryTask.Courier), d.Str("courier"));
            Restore.Set(task, nameof(DeliveryTask.TrackingCode), d.Str("trackingCode"));
            Restore.Set(task, nameof(DeliveryTask.Attempts), d.Int("attempts"));
            Restore.Set(task, nameof(DeliveryTask.LastAttemptAt), d.Date("lastAttemptAt"));
            Restore.Set(task, nameof(DeliveryTask.FailureReason), d.Str("failureReason"));
            Restore.Set(task, nameof(DeliveryTask.CreatedAt), created);
            Restore.Set(task, nameof(DeliveryTask.UpdatedAt), d.Date("updatedAt") ?? created);
            db.DeliveryTasks.Add(task);
            report.Count("tarefas de entrega");
        }

        foreach (var d in await Collection("statetransitions").Find(filter).ToListAsync(ct))
        {
            var type = d.Str("aggregateType");
            var transition = (StateTransition)Activator.CreateInstance(typeof(StateTransition), nonPublic: true)!;
            Restore.Set(transition, "Id", LegacyIds.For("statetransition", d.Id()));
            Restore.Set(transition, nameof(StateTransition.TenantId), tenantId);
            Restore.Set(transition, nameof(StateTransition.AggregateType), type);
            Restore.Set(transition, nameof(StateTransition.AggregateId), ObjectId.TryParse(d.Str("aggregateId"), out var aggregate) ? LegacyIds.For(type, aggregate).ToString() : d.Str("aggregateId"));
            Restore.Set(transition, nameof(StateTransition.FromState), d.Str("fromState"));
            Restore.Set(transition, nameof(StateTransition.ToState), d.Str("toState"));
            Restore.Set(transition, nameof(StateTransition.ExpectedState), d.NStr("expectedState"));
            Restore.Set(transition, nameof(StateTransition.IdempotencyKey), d.Str("idempotencyKey"));
            Restore.Set(transition, nameof(StateTransition.ContractVersion), d.Str("commandVersion", StateTransition.CommandVersion));
            Restore.Set(transition, nameof(StateTransition.ActorType), d.Str("actorType"));
            Restore.Set(transition, nameof(StateTransition.ActorId), d.Str("actorId"));
            Restore.Set(transition, nameof(StateTransition.ActorRole), d.Str("actorRole"));
            Restore.Set(transition, nameof(StateTransition.Reason), d.Str("reason"));
            Restore.Set(transition, nameof(StateTransition.CorrelationId), d.Str("correlationId"));
            Restore.Set(transition, nameof(StateTransition.CreatedAt), d.Date("createdAt") ?? clock.GetUtcNow());
            db.StateTransitions.Add(transition);
            report.Count("histórico de transições");
        }
    }

    /// <summary>Produto referenciado por texto (ObjectId do Nest) vira o id daqui; texto fora do formato fica como está.</summary>
    private static string LegacyProductRef(string value) =>
        ObjectId.TryParse(value, out var oid) ? LegacyIds.For("product", oid).ToString() : value;

    private async Task ImportPaymentSettingsAsync(BsonDocument filter, ObjectId legacyTenant, TenantId tenantId, byte[]? nestKey, MigrationReport report, CancellationToken ct)
    {
        var d = await Collection("settings").Find(filter).FirstOrDefaultAsync(ct);
        if (d is null)
        {
            return;
        }

        var settings = PaymentSettings.For(tenantId);
        settings.Update(d.Str("paymentGateway") == "mercadopago", d.Bool("mercadoPagoOfflineFallbackEnabled"), d.NStr("pixKey"), d.NStr("pixReceiverName"), d.NStr("pixCity"));
        if (d.NStr("mercadoPagoAccessToken") is { } stored)
        {
            // Decifra com a chave do Nest (AAD = campo + loja no Nest) e recifra com a chave da API .NET (AAD = loja nova).
            var token = NestSecrets.Decrypt(stored, $"settings.mercadoPagoAccessToken:{legacyTenant}", nestKey);
            if (token is null)
            {
                report.Warnings.Add("Token do Mercado Pago não pôde ser lido (informe --nest-settings-key): a loja precisa recadastrá-lo.");
            }
            else
            {
                settings.SetMercadoPagoToken(secrets.Protect(token, SecretContexts.MercadoPagoToken(tenantId)));
            }
        }

        db.PaymentSettings.Add(settings);
        report.Count("configuração de pagamento");
        ImportStoreSettings(d, tenantId, report);
    }

    /// <summary>Aparência e regras da loja (o resto do documento <c>settings</c>): tema, seções, mensagens, checkout.</summary>
    private void ImportStoreSettings(BsonDocument d, TenantId tenantId, MigrationReport report)
    {
        var now = clock.GetUtcNow();
        var store = StoreSettings.For(tenantId, d.Date("createdAt") ?? now);
        // Arranjo do dia: vai para a vitrine (StorefrontSettings), a fonte única que GET /daily-pick e GET /settings leem.
        // O produto muda de id (ObjectId → Guid determinístico do catálogo importado).
        Guid? dailyPick = d.NStr("dailyPickProductId") is { } pick && ObjectId.TryParse(pick, out var pickId)
            ? LegacyIds.For("product", pickId)
            : null;
        var cutoff = d.NLong("deliveryTimeCutoffHour") is { } hour and >= 0 and <= 23 ? (int)hour : (int?)null;
        if (dailyPick is not null || cutoff is not null)
        {
            var storefront = new StorefrontSettings(tenantId);
            _ = storefront.Set(dailyPick, cutoff);
            db.StorefrontSettings.Add(storefront);
            report.Count("arranjo do dia");
        }

        store.UpdateScalars(
            new StoreSettingsPatch(
                d.NLong("giftCardPrice"),
                d.NLong("deliveryFee"),
                d.NStr("alertEmails"),
                d.Contains("checkoutStrictWorkflow") ? d.Bool("checkoutStrictWorkflow") : null,
                d.Contains("assemblyQueueEnabled") ? d.Bool("assemblyQueueEnabled") : null,
                d.Contains("bouquetApprovalEnabled") ? d.Bool("bouquetApprovalEnabled") : null,
                d.NLong("bouquetApprovalWindowMinutes") is { } window ? (int)window : null,
                d.NStr("bouquetApprovalOnTimeout") is "ship" or "hold" ? d.Str("bouquetApprovalOnTimeout") : null,
                d.NStr("whatsappNumber"),
                d.NStr("inventorySourceOfTruth") is "product" or "balance" ? d.Str("inventorySourceOfTruth") : null),
            d.Date("updatedAt") ?? now);
        store.UpdateDocuments(Json(d, "theme"), Json(d, "homeSections"), Json(d, "savedThemes"), Json(d, "orderFields"), Json(d, "messageTemplates"), d.Date("updatedAt") ?? now, Json(d, "giftCardTemplates"));
        db.Set<StoreSettings>().Add(store);
        report.Count("configuração da loja");
    }

    /// <summary>Histórico de cobrança da assinatura (página Plano) e o contador de armazenamento de imagens.</summary>
    private async Task ImportBillingAndStorageAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var d in await Collection("billingevents").Find(filter).ToListAsync(ct))
        {
            BillingEventType? type = d.Str("type") switch
            {
                "subscription_activated" => BillingEventType.SubscriptionActivated,
                "payment_recovered" => BillingEventType.PaymentRecovered,
                "payment_failed" => BillingEventType.PaymentFailed,
                "subscription_canceled" => BillingEventType.SubscriptionCanceled,
                "downgraded" => BillingEventType.Downgraded,
                _ => null,
            };
            if (type is null)
            {
                report.Warnings.Add($"Evento de cobrança {d.Id()} com tipo desconhecido \"{d.Str("type")}\": ignorado.");
                continue;
            }

            var entry = BillingEvent.Record(tenantId, type.Value, d.NLong("amountCents"), d.Date("createdAt") ?? now);
            Restore.Set(entry, "Id", LegacyIds.For("billingevent", d.Id()));
            db.Set<BillingEvent>().Add(entry);
            report.Count("eventos de cobrança");
        }

        // Só o contador já semeado: sem semente, o BFF mede o uso real no próximo upload (needs-init), como no Nest.
        var storage = await Collection("tenant_storage").Find(filter).FirstOrDefaultAsync(ct);
        if (storage is not null && storage.Bool("initialized"))
        {
            db.Set<StorageUsage>().Add(StorageUsage.Seed(tenantId, storage.Long("usedBytes"), storage.Date("updatedAt") ?? now));
            report.Count("uso de armazenamento");
        }
    }

    /// <summary>Subdocumento/lista do Mongo como JSON puro (sem <c>_id</c> dos subdocumentos nem tipos estendidos).</summary>
    private static string? Json(BsonDocument d, string field)
    {
        if (!d.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return null;
        }

        var json = value.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        StripIds(node);
        return node?.ToJsonString();
    }

    private static void StripIds(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                obj.Remove("_id");
                foreach (var (_, child) in obj)
                {
                    StripIds(child);
                }

                break;
            case System.Text.Json.Nodes.JsonArray array:
                foreach (var child in array)
                {
                    StripIds(child);
                }

                break;
        }
    }

    // ── Pedidos ──

    // ── Caixas do PDV ──

    /// <summary>
    /// Sessões de caixa (abertas e fechadas), com fundo de troco, sangrias/suprimentos e a conferência do fechamento. Uma
    /// sessão ABERTA continua aberta no painel novo: o operador fecha lá, com o esperado calculado das vendas em dinheiro.
    /// </summary>
    private async Task ImportCashSessionsAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("cashsessions").Find(filter).ToListAsync(ct))
        {
            var operatorId = ObjectId.TryParse(d.Str("operatorId"), out var legacyOperator)
                ? LegacyIds.For("adminuser", legacyOperator)
                : LegacyIds.For("operator", d.Id());
            var openedAt = d.Date("openedAt") ?? d.Date("createdAt") ?? clock.GetUtcNow();
            var opened = CashSession.Open(tenantId, operatorId, d.Str("operatorName"), d.Long("openingFloat"), openedAt);
            if (opened.IsFailure)
            {
                report.Rejected.Add($"caixa {d.Id()}: {opened.Error.Message}");
                continue;
            }

            var session = opened.Value;
            Restore.Set(session, "Id", LegacyIds.For("cashsession", d.Id()));
            var movements = Restore.Get<List<CashMovement>>(session, "_movements");
            foreach (var m in d.Docs("movements"))
            {
                movements.Add(new CashMovement(
                    m.Str("type") == "sangria" ? CashMovementType.Sangria : CashMovementType.Suprimento,
                    m.Long("amount"), m.Str("reason"), m.Date("at") ?? openedAt, m.Str("by")));
            }

            if (d.Str("status") == "closed")
            {
                Restore.Set(session, nameof(CashSession.Status), CashSessionStatus.Closed);
                Restore.Set(session, nameof(CashSession.ClosedAt), d.Date("closedAt"));
                Restore.Set(session, nameof(CashSession.CountedCash), d.NLong("countedCash"));
                Restore.Set(session, nameof(CashSession.ExpectedCashAtClose), d.NLong("expectedCash"));
                Restore.Set(session, nameof(CashSession.Difference), d.NLong("difference"));
            }

            db.CashSessions.Add(session);
        }

        ClearDomainEvents(); // nada do que é importado vira evento (e-mail, webhook, cashback)
        await db.SaveChangesAsync(ct);
    }

    // ── Programa de fidelidade (configuração) ──

    /// <summary>
    /// Configuração do programa: cashback, níveis e regras de desconto. Pontos, automação de cupons e cashback por
    /// categoria ainda não existem no .NET: se a loja os usa, o relatório avisa o que fica para trás.
    /// </summary>
    private async Task ImportLoyaltyProgramAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var d = await Collection("loyaltyprograms").Find(filter).FirstOrDefaultAsync(ct);
        if (d is null)
        {
            return;
        }

        var program = LoyaltyProgram.DefaultFor(tenantId);
        var tiers = d.Docs("tiers").Select(t => new LoyaltyTier(
            t.Str("key"), t.Str("name"), (int)t.Long("minOrders"), (int)t.Long("minFlowerKinds"), t.Long("minSpent"),
            (decimal)t.Double("discountPercent"), t.Bool("freeShipping"))).ToList();
        var defaults = program.Extras;
        var review = d.Doc("reviewPoints");
        var r = defaults.ReviewPoints;
        var auto = d.Doc("automation");
        var a = defaults.Automation;
        static int I(BsonDocument? doc, string field, int fallback) => doc is not null && doc.Contains(field) ? (int)doc.Long(field) : fallback;
        var extras = new LoyaltyProgramExtras(
            d.Bool("requireOptIn", defaults.RequireOptIn),
            I(d, "pointsPerBrl", defaults.PointsPerBrl),
            I(d, "pointCentsValue", defaults.PointCentsValue),
            d.Contains("pointsMinRedemption") ? d.Long("pointsMinRedemption") : defaults.PointsMinRedemption,
            I(d, "pointsExpiryDays", defaults.PointsExpiryDays),
            new ReviewPointsTable(
                I(review, "ratingOnly", r.RatingOnly), I(review, "withText", r.WithText), I(review, "withLongText", r.WithLongText),
                I(review, "withPhoto", r.WithPhoto), I(review, "withPhotoAndLongText", r.WithPhotoAndLongText), I(review, "longTextMinLength", r.LongTextMinLength)),
            I(d, "referralPoints", defaults.ReferralPoints),
            I(d, "referralInviteePercent", defaults.ReferralInviteePercent),
            [.. d.Docs("cashbackByCategory").Select(c => new CategoryCashback(c.Str("categoryId"), (decimal)c.Double("percent")))],
            new CouponAutomation(
                I(auto, "abandonedCartPercent", a.AbandonedCartPercent), I(auto, "abandonedCartValidDays", a.AbandonedCartValidDays),
                I(auto, "winBackPercent", a.WinBackPercent), I(auto, "winBackAfterDays", a.WinBackAfterDays), I(auto, "winBackValidDays", a.WinBackValidDays),
                I(auto, "occasionPercent", a.OccasionPercent), I(auto, "occasionReminderDays", a.OccasionReminderDays), I(auto, "occasionValidDays", a.OccasionValidDays)));
        var spec = new LoyaltyProgramSpec(
            d.Bool("enabled", program.Enabled),
            d.Contains("cashbackPercent") ? (decimal)d.Double("cashbackPercent") : program.CashbackPercent,
            d.Contains("cashbackMinRedemption") ? d.Long("cashbackMinRedemption") : program.CashbackMinRedemption,
            d.Contains("cashbackExpiryDays") ? (int)d.Long("cashbackExpiryDays") : program.CashbackExpiryDays,
            d.Str("couponStackingMode") == "cumulative" ? StackingMode.Cumulative : StackingMode.BestOf,
            d.Contains("maxTotalDiscountPercent") ? (int)d.Long("maxTotalDiscountPercent") : program.MaxTotalDiscountPercent,
            d.Contains("maxCashbackPercentOfOrder") ? (int)d.Long("maxCashbackPercentOfOrder") : program.MaxCashbackPercentOfOrder,
            d.Bool("allowCashbackWithCoupon", program.AllowCashbackWithCoupon),
            tiers.Count > 0 ? tiers : program.Tiers,
            extras);
        var updated = program.Update(spec);
        if (updated.IsFailure)
        {
            report.Rejected.Add($"programa de fidelidade: {updated.Error.Message}");
            return;
        }

        Restore.Set(program, "Id", LegacyIds.For("loyaltyprogram", d.Id()));
        db.LoyaltyPrograms.Add(program);
        ClearDomainEvents(); // nada do que é importado vira evento (e-mail, webhook, cashback)
        await db.SaveChangesAsync(ct);

        // O Nest guarda a indicação só como configuração (não credita nem dá o desconto): o .NET faz o mesmo.
        if (extras.ReferralPoints > 0 && extras.ReferralInviteePercent > 0 && d.Bool("enabled"))
        {
            report.Warnings.Add("Fidelidade: a indicação (pontos e desconto do indicado) é só configuração, nos dois sistemas.");
        }
    }

    /// <summary>
    /// Carteiras e o razão inteiro (append-only). Os lotes guardam o saldo restante e a validade de origem; o saldo da
    /// carteira é recalculado dos lotes. Chaves de pedido passam a apontar para o id novo do pedido (o cancelamento
    /// de um pedido migrado precisa achar o lote que ele gerou).
    /// </summary>
    private async Task ImportLoyaltyAccountsAsync(BsonDocument filter, TenantId tenantId, MigrationReport report, CancellationToken ct)
    {
        var accounts = await Collection("loyaltyaccounts").Find(filter).ToListAsync(ct);
        if (accounts.Count == 0)
        {
            return;
        }

        var entries = (await Collection("loyaltyentries").Find(filter).ToListAsync(ct)).ToLookup(e => e.Oid("accountId"));
        var entryCtor = typeof(LoyaltyEntry).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 10);
        long cashback = 0, points = 0;
        foreach (var d in accounts)
        {
            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var account = LoyaltyAccount.Open(tenantId, d.Str("email"), created);
            var accountId = LegacyIds.For("loyaltyaccount", d.Id());
            Restore.Set(account, "Id", accountId);
            account.RememberName(d.NStr("name"));
            Restore.Set(account, nameof(LoyaltyAccount.OptInAt), d.Date("optInAt"));
            Restore.Set(account, nameof(LoyaltyAccount.OrdersCount), d.Int("ordersCount"));
            Restore.Set(account, nameof(LoyaltyAccount.TotalSpentCents), d.Long("totalSpent"));
            Restore.Set(account, nameof(LoyaltyAccount.FlowerKinds), d.TryGetValue("flowerKinds", out var kinds) && kinds.IsBsonArray
                ? kinds.AsBsonArray.Where(k => k.IsString).Select(k => k.AsString).ToList()
                : new List<string>());
            Restore.Set(account, nameof(LoyaltyAccount.TierKey), d.Str("tierKey"));
            Restore.Set(account, nameof(LoyaltyAccount.LastActivityAt), d.Date("lastActivityAt"));

            long cashbackLeft = 0, pointsLeft = 0;
            foreach (var e in entries[d.Id()])
            {
                var currency = e.Str("kind") == "points" ? LoyaltyCurrency.Points : LoyaltyCurrency.Cashback;
                var amount = e.Long("amount");
                var remaining = amount > 0 ? Math.Clamp(e.Long("remaining"), 0, amount) : 0;
                var kind = e.Str("reason") switch
                {
                    "order_earned" => LoyaltyEntryKind.Earn,
                    "review_approved" => LoyaltyEntryKind.ReviewReward,
                    "redeemed" => LoyaltyEntryKind.Redeem,
                    "reversed" => amount > 0 ? LoyaltyEntryKind.RedeemReversal : LoyaltyEntryKind.Revoke,
                    "expired" => LoyaltyEntryKind.Expire,
                    _ => LoyaltyEntryKind.Adjust,
                };
                if (amount == 0)
                {
                    continue;
                }

                var entry = (LoyaltyEntry)entryCtor.Invoke([
                    tenantId, accountId, kind, amount, remaining, e.Date("expiresAt"), LegacyDedupeKey(e.Str("dedupeKey"), e.Id()),
                    e.Str("description")[..Math.Min(e.Str("description").Length, 200)], e.Date("createdAt") ?? created, currency]);
                Restore.Set(entry, "Id", LegacyIds.For("loyaltyentry", e.Id()));
                db.LoyaltyEntries.Add(entry);
                if (currency == LoyaltyCurrency.Points)
                {
                    pointsLeft += remaining;
                }
                else
                {
                    cashbackLeft += remaining;
                }
            }

            Restore.Set(account, nameof(LoyaltyAccount.CashbackBalance), cashbackLeft);
            Restore.Set(account, nameof(LoyaltyAccount.PointsBalance), pointsLeft);
            if (cashbackLeft != d.Long("cashbackBalance") || pointsLeft != d.Long("pointsBalance"))
            {
                report.Warnings.Add($"Carteira {d.Id()}: saldo recalculado pelo razão ({cashbackLeft} centavos, {pointsLeft} pontos) difere do cache do Nest ({d.Long("cashbackBalance")}, {d.Long("pointsBalance")}).");
            }

            cashback += cashbackLeft;
            points += pointsLeft;
            db.LoyaltyAccounts.Add(account);
            report.Count("carteira de fidelidade");
        }

        ClearDomainEvents(); // nada do que é importado vira evento (e-mail, webhook, cashback)
        await db.SaveChangesAsync(ct);
        report.Reconciliation.Add(("carteiras de fidelidade", accounts.Count, await db.LoyaltyAccounts.CountAsync(ct)));
        report.Reconciliation.Add(("extrato de fidelidade", await Collection("loyaltyentries").CountDocumentsAsync(With(filter, new BsonDocument("amount", new BsonDocument("$ne", 0))), cancellationToken: ct),
            await db.LoyaltyEntries.CountAsync(ct)));
        report.Warnings.Add($"Fidelidade migrada: {accounts.Count} carteira(s), {cashback} centavos de cashback e {points} pontos em aberto.");
    }

    /// <summary>Chave de pedido (<c>cashback:earn:&lt;ObjectId&gt;</c>) passa a usar o id novo do pedido; as outras ficam, com a origem.</summary>
    private static string LegacyDedupeKey(string key, ObjectId entryId)
    {
        var parts = key.Split(':');
        if (parts.Length == 3 && parts[0] is "cashback" or "points" && parts[1] is "earn" or "redeem" && ObjectId.TryParse(parts[2], out var orderId))
        {
            return $"{parts[0]}:{parts[1]}:{LegacyIds.For("order", orderId)}";
        }

        return key.Length is > 0 and <= 160 ? key : $"nest:{entryId}";
    }

    private static ObjectId? CashSessionOf(BsonDocument order) =>
        order.TryGetValue("cashSessionId", out var v) && (v.IsObjectId || (v.IsString && ObjectId.TryParse(v.AsString, out _)))
            ? v.IsObjectId ? v.AsObjectId : ObjectId.Parse(v.AsString)
            : null;

    private async Task ImportOrdersAsync(BsonDocument filter, TenantId tenantId, Dictionary<ObjectId, Guid> customers, MigrationReport report, CancellationToken ct)
    {
        foreach (var d in await Collection("orders").Find(filter).ToListAsync(ct))
        {
            var items = d.Docs("items").Select(i => new OrderItem(new ProductId(LegacyIds.For("product", i.Str("productId"))), i.NStr("variantId"), i.NStr("variantLabel"),
                i.Str("name"), i.NStr("sku"), i.Long("unitPrice"), i.Long("unitCost"), i.Int("quantity"))).ToList();
            var method = d.Str("deliveryMethod") == "entrega" ? DeliveryMethod.Entrega : DeliveryMethod.Retirada;
            var address = d.Doc("address") is { } a && method == DeliveryMethod.Entrega
                ? new DeliveryAddress(a.Str("recipientName"), a.Str("street"), a.Str("number"), a.Str("complement"), a.Str("neighborhood"), a.Str("city"), a.Str("state"), a.Str("zipCode"), a.Str("deliveryNotes"))
                : null;
            var totals = new OrderTotals(d.Long("subtotal"), d.Long("discount"), d.Long("deliveryFee"), d.Long("giftCardFee"), d.Long("cashbackUsed"), d.Long("tierDiscount"));
            var customerId = d.Oid("customerId") is { } c && customers.TryGetValue(c, out var mapped) ? mapped : (Guid?)null;
            var orderId = new OrderId(LegacyIds.For("order", d.Id()));
            var created = d.Date("createdAt") ?? clock.GetUtcNow();
            var gift = d.Doc("giftCard") is { } g
                ? new GiftCard(
                    g.Str("message"),
                    g.Str("from"),
                    g.Str("to"),
                    g.Doc("template") is { } gt && gt.Doc("textBox") is { } tb
                        ? new GiftCardTemplateSnapshot(
                            gt.Str("id"),
                            gt.Str("name"),
                            gt.Str("frontImage"),
                            gt.Str("backImage"),
                            gt.Str("finish"),
                            new GiftCardTextBox((decimal)tb.Double("x"), (decimal)tb.Double("y"), (decimal)tb.Double("w"), (decimal)tb.Double("h")),
                            gt.Str("inkColor"),
                            (decimal)gt.Double("widthMm"),
                            (decimal)gt.Double("heightMm"))
                        : null)
                : null;
            var placed = Order.Place(orderId, new OrderPlacement(tenantId, d.NStr("idempotencyKey"),
                new CustomerContact(d.Str("customerName"), d.Str("customerPhone"), d.NStr("customerEmail")?.ToLowerInvariant()), customerId, items, totals, method,
                address, DateOnly.TryParse(d.NStr("deliveryDate"), System.Globalization.CultureInfo.InvariantCulture, out var day) ? day : null,
                Window(d.NStr("deliveryTimeWindow")), null, null, gift, null, d.NStr("couponCode"), Substitution(d.Str("substitutionMode"))), created);
            if (Skip(placed, $"pedido {d.Id()}", report))
            {
                report.RejectedOrders.Add(d.Id());
                continue;
            }

            var order = placed.Value.Order;
            var status = Status(d.Str("status"));
            Restore.Set(order, nameof(Order.Status), status);

            // Fidelidade: a carteira, e se o pedido já entrou nos totais ou já foi estornado (o cancelamento depende disso).
            if (d.Oid("loyaltyAccountId") is { } loyaltyAccount)
            {
                Restore.Set(order, nameof(Order.LoyaltyAccountId), (Guid?)LegacyIds.For("loyaltyaccount", loyaltyAccount));
            }

            if (d.Date("loyaltyAccruedAt") is { } accruedAt)
            {
                Restore.Set(order, nameof(Order.LoyaltyAccruedAt), (DateTimeOffset?)accruedAt);
            }

            if (d.Date("loyaltyReversedAt") is { } reversedAt)
            {
                Restore.Set(order, nameof(Order.LoyaltyReversedAt), (DateTimeOffset?)reversedAt);
            }

            // Marcadores das réguas: o que o Nest já enviou não sai de novo. Pedido entregue sem data de entrega
            // (anterior ao campo) fica sem convite: melhor do que convidar o histórico inteiro.
            Restore.Set(order, nameof(Order.DeliveredAt), d.Date("deliveredAt"));
            Restore.Set(order, nameof(Order.RecoveryEmailSentAt), d.Date("recoveryEmailSentAt"));
            Restore.Set(order, nameof(Order.ReviewInviteSentAt), d.Date("reviewInviteSentAt"));
            if (d.Long("total") != order.TotalCents)
            {
                report.Warnings.Add($"Pedido {d.Id()}: total recalculado {order.TotalCents} ≠ {d.Long("total")} do Nest; mantido o do Nest.");
                Restore.Set(order, nameof(Order.TotalCents), d.Long("total"));
            }

            var history = Restore.Get<List<StatusChange>>(order, "_history");
            history.Clear();
            history.Add(new StatusChange(null, OrderStatus.Pendente, created, null, "customer", "Pedido criado (sistema anterior)", null));
            if (status != OrderStatus.Pendente)
            {
                history.Add(new StatusChange(OrderStatus.Pendente, status, d.Date("updatedAt") ?? created, null, "system", "Estado migrado do sistema anterior", null));
            }

            // O link de acompanhamento que o cliente já tem continua valendo: o Nest guardava o token em claro; aqui fica o hash.
            if (d.NStr("accessToken") is { } token)
            {
                Restore.Set(order, nameof(Order.AccessTokenHash), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))));
            }

            Restore.Set(order, nameof(Order.PaymentStatus), d.Str("paymentStatus", "pending"));
            Restore.Set(order, nameof(Order.PaymentInitializationStatus), d.Str("paymentInitializationStatus", "ready"));
            Restore.Set(order, nameof(Order.PaymentRail), d.NStr("paymentRail"));
            Restore.Set(order, nameof(Order.PixCode), d.Str("pixCode"));
            Restore.Set(order, nameof(Order.Origin), d.Str("origin", "online"));
            if (CashSessionOf(d) is { } cashSession)
            {
                Restore.Set(order, nameof(Order.CashSessionId), (Guid?)LegacyIds.For("cashsession", cashSession));
            }

            Restore.Set(order, nameof(Order.PaymentMethod), d.Str("paymentMethod", "pix"));
            Restore.Set(order, nameof(Order.RefundStatus), d.Str("refundStatus", "not_required"));
            Restore.Set(order, nameof(Order.RefundedAmountCents), d.Long("refundedAmount"));
            Restore.Set(order, nameof(Order.UpdatedAt), d.Date("updatedAt") ?? created);
            db.Orders.Add(order);
            report.Count("pedidos");
            ImportPaymentIntent(d, order, report);
        }
    }

    /// <summary>Pedido PAGO ganha a intenção de pagamento: reembolsar um pedido migrado continua possível (ADR 0008).</summary>
    private void ImportPaymentIntent(BsonDocument d, Order order, MigrationReport report)
    {
        if (d.Str("paymentStatus") is not ("approved" or "refunded"))
        {
            return;
        }

        var rail = d.NStr("gatewayPaymentId") is not null ? PaymentRail.MercadoPago : PaymentRail.PixOffline;
        var paidAt = d.Date("updatedAt") ?? order.CreatedAt;
        var intent = PaymentIntent.Open(order.TenantId, order.Id, order.TotalCents, rail, order.PixCode.Length > 0 ? order.PixCode : "migrado", d.NStr("gatewayPaymentId"), false, order.CreatedAt);
        intent.RecordProviderStatus(ProviderPaymentStatus.Approved, order.TotalCents, $"import:{d.Id()}", paidAt);
        if (d.Long("refundedAmount") is > 0 and var refunded)
        {
            intent.ReserveRefund(Math.Min(refunded, order.TotalCents));
            intent.CompleteRefund(Math.Min(refunded, order.TotalCents));
        }

        intent.ClearDomainEvents();
        db.PaymentIntents.Add(intent);
        report.Count("intenções de pagamento");
    }

    // ── Conferência ──

    private async Task ReconcileAsync(BsonDocument filter, MigrationReport report, CancellationToken ct)
    {
        // Origem = o que está no Mongo MENOS o que foi recusado (com --force); destino = o que ficou no PostgreSQL.
        var products = (await Collection("products").Find(filter).ToListAsync(ct)).Where(p => !report.RejectedProducts.Contains(p.Id())).ToList();
        var orders = (await Collection("orders").Find(filter).ToListAsync(ct)).Where(o => !report.RejectedOrders.Contains(o.Id())).ToList();
        var rejectedPeople = report.Rejected.Count(r => r.StartsWith("cliente", StringComparison.Ordinal));
        var rejectedStaff = report.Rejected.Count(r => r.StartsWith("usuário", StringComparison.Ordinal));

        report.Reconciliation.Add(("produtos", products.Count, await db.Products.CountAsync(ct)));
        report.Reconciliation.Add(("vídeos de produtos", products.Sum(p => p.Docs("videos").Count()), await db.Products.SelectMany(p => p.Videos).CountAsync(ct)));
        report.Reconciliation.Add(("pedidos", orders.Count, await db.Orders.CountAsync(ct)));
        report.Reconciliation.Add((
            "caixas do PDV",
            await Collection("cashsessions").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("caixa", StringComparison.Ordinal)),
            await db.CashSessions.CountAsync(ct)));
        report.Reconciliation.Add(("clientes", await Collection("customers").CountDocumentsAsync(filter, cancellationToken: ct) - rejectedPeople, await db.Customers.CountAsync(ct)));
        report.Reconciliation.Add(("equipe", await Collection("adminusers").CountDocumentsAsync(filter, cancellationToken: ct) - rejectedStaff, await db.StaffUsers.CountAsync(ct)));

        report.Reconciliation.Add(("pontos de retirada", await Collection("pickuppoints").CountDocumentsAsync(filter, cancellationToken: ct), await db.PickupPoints.CountAsync(ct)));
        report.Reconciliation.Add((
            "campanhas",
            await Collection("campaigns").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("campanha", StringComparison.Ordinal)),
            await db.Campaigns.CountAsync(ct)));

        report.Reconciliation.Add((
            "oficinas",
            await Collection("events").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("oficina", StringComparison.Ordinal)),
            await db.Workshops.CountAsync(ct)));
        report.Reconciliation.Add((
            "inscrições em oficinas",
            await Collection("registrations").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("inscrição", StringComparison.Ordinal)),
            await db.WorkshopRegistrations.CountAsync(ct)));

        report.Reconciliation.Add(("pedidos personalizados", await Collection("custom_order_requests").CountDocumentsAsync(filter, cancellationToken: ct), await db.CustomOrderRequests.CountAsync(ct)));
        report.Reconciliation.Add((
            "orçamentos",
            await Collection("customquotes").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("orçamento", StringComparison.Ordinal)),
            await db.CustomQuotes.CountAsync(ct)));

        report.Reconciliation.Add((
            "execuções (expedição)",
            await Collection("fulfillments").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("execução", StringComparison.Ordinal)),
            await db.Fulfillments.CountAsync(ct)));
        report.Reconciliation.Add((
            "tarefas de entrega",
            await Collection("deliverytasks").CountDocumentsAsync(filter, cancellationToken: ct) - report.Rejected.Count(r => r.StartsWith("tarefa de entrega", StringComparison.Ordinal)),
            await db.DeliveryTasks.CountAsync(ct)));
        report.Reconciliation.Add(("histórico de transições", await Collection("statetransitions").CountDocumentsAsync(filter, cancellationToken: ct), await db.StateTransitions.CountAsync(ct)));

        // Unidades em estoque: a soma de product.stock no Nest = soma do saldo dos lotes aqui.
        report.Reconciliation.Add(("unidades em estoque", products.Sum(p => (long)Math.Max(0, p.Int("stock"))), await db.StockItems.SumAsync(s => (long)s.OnHand, ct)));

        // Faturamento: a soma dos totais dos pedidos tem que ser a mesma, centavo a centavo.
        report.Reconciliation.Add(("soma dos pedidos (centavos)", orders.Sum(o => o.Long("total")), await db.Orders.SumAsync(o => o.TotalCents, ct)));
    }

    // ── Apoio ──

    private IMongoCollection<BsonDocument> Collection(string name) => mongo.GetCollection<BsonDocument>(name);

    /// <summary>
    /// Filtro da loja + condição extra, numa CÓPIA. <c>BsonDocument.Merge</c> altera o documento base: usado
    /// aqui, o filtro de lotes (<c>quantity &gt; 0</c>) grudou no filtro da loja e a busca de produtos voltou
    /// vazia. Quem pegou foi a conferência no fim (que recusou gravar a migração pela metade).
    /// </summary>
    private static BsonDocument With(BsonDocument tenantFilter, BsonDocument extra)
    {
        var copy = new BsonDocument(tenantFilter);
        foreach (var element in extra)
        {
            copy[element.Name] = element.Value;
        }

        return copy;
    }

    private static bool Skip<T>(Result<T> result, string what, MigrationReport report)
    {
        if (result.IsSuccess)
        {
            return false;
        }

        report.Rejected.Add($"{what}: {result.Error.Message}");
        return true;
    }

    private void ClearDomainEvents()
    {
        foreach (var entry in db.ChangeTracker.Entries<IAggregateRoot>())
        {
            entry.Entity.ClearDomainEvents();
        }
    }

    /// <summary>
    /// Re-ensaio (<c>--replace</c>): apaga a loja inteira do PostgreSQL. A lista de tabelas é DESCOBERTA (toda
    /// tabela com <c>tenant_id</c>), não escrita à mão: módulo novo não fica esquecido. A ordem das chaves
    /// estrangeiras se resolve sozinha, em passadas: o que falha por FK volta na passada seguinte (savepoint).
    /// </summary>
    private async Task DeleteTenantAsync(TenantId tenantId, CancellationToken ct)
    {
        var tables = await db.Database.SqlQueryRaw<string>(
            "SELECT table_name AS \"Value\" FROM information_schema.columns WHERE column_name = 'tenant_id' AND table_schema = 'public'").ToListAsync(ct);
        for (var pass = 0; tables.Count > 0 && pass < 20; pass++)
        {
            var failed = new List<string>();
            foreach (var table in tables)
            {
                // Nome de tabela não pode ser parâmetro SQL: vem do information_schema E é validado como identificador simples.
                if (!System.Text.RegularExpressions.Regex.IsMatch(table, "^[a-z_][a-z0-9_]*$"))
                {
                    throw new InvalidOperationException($"Nome de tabela inesperado: {table}");
                }

                await db.Database.ExecuteSqlRawAsync("SAVEPOINT replace_tenant", ct);
                try
                {
#pragma warning disable EF1002 // identificador validado acima; o valor (tenant) vai como parâmetro
                    await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\" WHERE tenant_id = {{0}}", [tenantId.Value], ct);
#pragma warning restore EF1002
                    await db.Database.ExecuteSqlRawAsync("RELEASE SAVEPOINT replace_tenant", ct);
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.ForeignKeyViolation)
                {
                    await db.Database.ExecuteSqlRawAsync("ROLLBACK TO SAVEPOINT replace_tenant", ct);
                    failed.Add(table);
                }
            }

            tables = failed;
        }

        await db.Database.ExecuteSqlAsync($"DELETE FROM tenants WHERE id = {tenantId.Value}", ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Variação com id fora do formato atual (<c>var_</c> + 24 hex; dado antigo do Nest) ganha um id NOVO e
    /// DETERMINÍSTICO (hash do id antigo): o produto não é recusado e o ensaio seguinte gera o mesmo id.
    /// </summary>
    private static string? VariantIdFor(BsonDocument product, BsonDocument variant, MigrationReport report)
    {
        var legacy = variant.NStr("id");
        if (legacy is null || VariantId.IsValid(legacy))
        {
            return legacy;
        }

        var normalized = $"var_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{product.Id()}:{legacy}")))[..24]}";
        report.Warnings.Add($"{product.Str("name")}: variação \"{variant.Str("label")}\" tinha id fora do padrão ({legacy}) e passou a {normalized}.");
        return normalized;
    }

    private static IEnumerable<string> CategoryIds(BsonDocument d) =>
        d.TryGetValue("categoryIds", out var v) && v.IsBsonArray ? v.AsBsonArray.Where(x => x.IsObjectId).Select(x => x.AsObjectId.ToString()) : [];

    private static ProductCategory ParseCategory(string value) => value switch
    {
        "romance" => ProductCategory.Romance,
        "eventos" => ProductCategory.Eventos,
        "presentes" => ProductCategory.Presentes,
        "cartoes" => ProductCategory.Cartoes,
        _ => ProductCategory.Buques,
    };

    private static OrderStatus Status(string value) => OrderStatusContract.Parse(value) ?? OrderStatus.Pendente;

    private static DeliveryWindow? Window(string? value) => value switch
    {
        "manha" => DeliveryWindow.Manha,
        "tarde" => DeliveryWindow.Tarde,
        "noite" => DeliveryWindow.Noite,
        _ => null,
    };

    private static SubstitutionMode Substitution(string value) => value switch
    {
        "exact" => SubstitutionMode.Exact,
        "preapproved" => SubstitutionMode.Preapproved,
        _ => SubstitutionMode.AskMe,
    };

    private static string Zip(long value) => value.ToString("00000000", System.Globalization.CultureInfo.InvariantCulture);
}
