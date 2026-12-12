using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Abstractions;
using Floruna.Application.Payments;
using Floruna.Infrastructure.Persistence;
using Floruna.Migration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Testcontainers.MongoDb;

namespace Floruna.Api.IntegrationTests.Migration;

/// <summary>
/// ETL Nest (Mongo) → .NET (PostgreSQL), ponta a ponta: semeia um Mongo no FORMATO dos schemas do Nest,
/// migra a loja e confere PELA API .NET que ela funciona (logins antigos, link de pedido, estoque, gateway).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class NestMigrationTests(FlorunaApiFactory factory) : IAsyncLifetime
{
    /// <summary>Hash gerado pelo bcryptjs do próprio Nest (cost 10) para "senha-antiga-do-nest".</summary>
    private const string NestBcryptHash = "$2b$10$d6psnsDqDM1Zm577SQtmxujdjsmFWqEiRsJmHqw.KOJN2d9N2tR6G";
    private const string OldPassword = "senha-antiga-do-nest";
    private const string MercadoPagoToken = "APP_USR-token-da-loja-no-nest";
    private static readonly byte[] NestKey = RandomNumberGenerator.GetBytes(32);

    private readonly MongoDbContainer _mongo = new MongoDbBuilder("mongo:7").Build();

    public Task InitializeAsync() => _mongo.StartAsync();

    public Task DisposeAsync() => _mongo.DisposeAsync().AsTask();

    [Fact]
    public async Task Migrated_store_works_through_the_new_api()
    {
        var seed = await SeedStoreAsync();

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, NestSettingsKey: NestKey));

        report.Committed.ShouldBeTrue(ReportFormatter.Format(report));
        report.Reconciled.ShouldBeTrue();
        report.Imported["produtos"].ShouldBe(2);
        report.Imported["pedidos"].ShouldBe(2);
        var store = factory.ForStore(seed.Slug);

        // Equipe e clientes entram com a senha de SEMPRE (hash bcryptjs do Nest).
        var staffLogin = await store.PostAsJsonAsync("/api/v1/auth/admin/login", new { email = seed.StaffEmail, password = OldPassword });
        staffLogin.StatusCode.ShouldBe(HttpStatusCode.OK, await staffLogin.Content.ReadAsStringAsync());
        using var staffBody = await staffLogin.ReadJsonAsync();
        var admin = factory.ForStore(seed.Slug, staffBody.Data().GetProperty("accessToken").GetString());

        var customerLogin = await store.PostAsJsonAsync("/api/v1/auth/login", new { email = seed.CustomerEmail, password = OldPassword });
        customerLogin.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var customerBody = await customerLogin.ReadJsonAsync();
        var customer = factory.ForStore(seed.Slug, customerBody.Data().GetProperty("accessToken").GetString());
        using (var mine = await (await customer.GetAsync("/api/v1/orders/me")).ReadJsonAsync())
        {
            mine.Data().GetProperty("orders").EnumerateArray().ShouldHaveSingleItem().GetProperty("status").GetString().ShouldBe("entregue");
        }

        // O link de acompanhamento que o cliente recebeu do Nest continua abrindo o pedido.
        var orderId = LegacyIds.For("order", seed.PaidOrder);
        var tracking = await store.GetAsync($"/api/v1/orders/{orderId}?token={seed.AccessToken}");
        tracking.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var order = await tracking.ReadJsonAsync())
        {
            order.Data().GetProperty("order").GetProperty("total").GetInt64().ShouldBe(21_500);
            order.Data().GetProperty("order").GetProperty("paymentStatus").GetString().ShouldBe("approved");
        }

        // Vitrine e estoque: saldo do Nest, lotes com validade (FEFO preservado).
        using (var products = await (await store.GetAsync("/api/v1/products")).ReadJsonAsync())
        {
            products.Data().GetProperty("total").GetInt32().ShouldBe(2);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var roses = LegacyIds.For("product", seed.Roses);
            var lots = await db.StockLots.IgnoreQueryFilters().Where(l => l.TenantId == new Floruna.SharedKernel.TenantId(report.TenantId))
                .OrderBy(l => l.ExpiresAt).Select(l => new { l.ProductId, l.Remaining, l.ExpiresAt }).ToListAsync();
            lots.Where(l => l.ProductId.Value == roses).Select(l => l.Remaining).ShouldBe([1, 6]); // saldo 7: fica o lote que vence depois inteiro
            (await db.OutboxMessages.CountAsync(m => m.TenantId == report.TenantId)).ShouldBe(0); // histórico não dispara e-mail

            // Token do gateway: decifrado com a chave do Nest e recifrado com a chave da API .NET.
            var settings = await db.PaymentSettings.IgnoreQueryFilters().SingleAsync(s => s.TenantId == new Floruna.SharedKernel.TenantId(report.TenantId));
            scope.ServiceProvider.GetRequiredService<ISecretProtector>()
                .Unprotect(settings.MercadoPagoTokenCiphertext!, SecretContexts.MercadoPagoToken(settings.TenantId)).ShouldBe(MercadoPagoToken);
        }

        // Loja publicada continua no ar; aparência, contato e "arranjo do dia" (com o id novo do produto) vêm junto.
        using (var current = await (await store.GetAsync("/api/v1/tenants/current")).ReadJsonAsync())
        {
            current.Data().GetProperty("live").GetBoolean().ShouldBeTrue();
            current.Data().GetProperty("locales").GetProperty("supported").EnumerateArray().Select(l => l.GetString()).ShouldBe(["pt-BR", "en-US"]);
        }

        using (var publicSettings = await (await store.GetAsync("/api/v1/settings")).ReadJsonAsync())
        {
            var cfg = publicSettings.Data().GetProperty("settings");
            cfg.GetProperty("giftCardPrice").GetInt64().ShouldBe(790);
            cfg.GetProperty("whatsappNumber").GetString().ShouldBe("5511988887777");
            cfg.GetProperty("dailyPickProductId").GetString().ShouldBe(LegacyIds.For("product", seed.Roses).ToString());
            cfg.GetProperty("theme").GetProperty("primaryColor").GetString().ShouldBe("#123456");
            cfg.GetProperty("theme").GetProperty("tagline").GetString().ShouldBe("Flores com alma");
            var sections = cfg.GetProperty("homeSections").EnumerateArray().ToList();
            sections.Select(h => h.GetProperty("key").GetString()).ShouldBe(["hero", "stats"]);
            sections[1].GetProperty("enabled").GetBoolean().ShouldBeFalse();
            sections[0].TryGetProperty("_id", out _).ShouldBeFalse();
        }

        using (var history = await (await admin.GetAsync("/api/v1/billing/history")).ReadJsonAsync())
        {
            var entry = history.Data().GetProperty("events").EnumerateArray().ShouldHaveSingleItem();
            entry.GetProperty("type").GetString().ShouldBe("subscription_activated");
            entry.GetProperty("amountCents").GetInt64().ShouldBe(14_900);
        }

        // Pedido pago migrado continua reembolsável (tem intenção de pagamento).
        using var intent = await (await admin.GetAsync($"/api/v1/payments/intents?orderId={orderId}")).ReadJsonAsync();
        intent.Data().GetProperty("paymentIntent").GetProperty("status").GetString().ShouldBe("paid");
        intent.Data().GetProperty("paymentIntent").GetProperty("refundableAmount").GetInt64().ShouldBe(21_500);
    }

    [Fact]
    public async Task Rerun_is_refused_and_replace_rebuilds_with_the_same_ids()
    {
        var seed = await SeedStoreAsync();
        (await MigrateAsync(new MigrationRequest(seed.Slug))).Committed.ShouldBeTrue();

        var again = await MigrateAsync(new MigrationRequest(seed.Slug));
        again.Committed.ShouldBeFalse();
        again.Blockers.ShouldContain(b => b.Contains("--replace", StringComparison.Ordinal));

        var replaced = await MigrateAsync(new MigrationRequest(seed.Slug, Replace: true));
        replaced.Committed.ShouldBeTrue(ReportFormatter.Format(replaced));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var tenant = new Floruna.SharedKernel.TenantId(replaced.TenantId);
        (await db.Products.IgnoreQueryFilters().CountAsync(p => p.TenantId == tenant)).ShouldBe(2); // sem duplicar
        (await db.Products.IgnoreQueryFilters().AnyAsync(p => p.Id == new Domain.Catalog.ProductId(LegacyIds.For("product", seed.Roses)))).ShouldBeTrue();
    }

    [Fact]
    public async Task Dry_run_reports_and_writes_nothing()
    {
        var seed = await SeedStoreAsync();

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, DryRun: true));

        report.Committed.ShouldBeFalse();
        report.Reconciled.ShouldBeTrue();
        report.Imported["pedidos"].ShouldBe(2);
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<FlorunaDbContext>().Tenants.AnyAsync(t => t.Id == new Floruna.SharedKernel.TenantId(report.TenantId))).ShouldBeFalse();
    }

    [Fact]
    public async Task Courtesy_trial_of_a_plan_other_than_pro_is_preserved()
    {
        var seed = await SeedStoreAsync();
        await Db().GetCollection<BsonDocument>("tenants").UpdateOneAsync(
            new BsonDocument("_id", seed.Tenant),
            Builders<BsonDocument>.Update.Set("plan", "free").Set("trialPlan", "complete").Set("trialEndsAt", DateTime.UtcNow.AddDays(30)));

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, DryRun: true));

        report.Warnings.ShouldContain(w => w.Contains("Cortesia do plano Complete preservada", StringComparison.Ordinal));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var committed = await MigrateAsync(new MigrationRequest(seed.Slug));
        committed.Committed.ShouldBeTrue(ReportFormatter.Format(committed));
        var tenant = await db.Tenants.SingleAsync(t => t.Id == new Floruna.SharedKernel.TenantId(committed.TenantId));
        tenant.TrialPlan.ShouldBe(Floruna.Domain.Platform.TenantPlan.Complete);
        tenant.EffectivePlan(DateTimeOffset.UtcNow).ShouldBe(Floruna.Domain.Platform.TenantPlan.Complete);
    }

    [Fact]
    public async Task Product_videos_and_priceless_drafts_are_migrated_and_reconciled()
    {
        var seed = await SeedStoreAsync();
        var tenantDoc = await Db().GetCollection<BsonDocument>("tenants").Find(new BsonDocument("slug", seed.Slug)).FirstAsync();
        var category = (await Db().GetCollection<BsonDocument>("categories").Find(new BsonDocument("tenantId", tenantDoc["_id"])).FirstAsync())["_id"].AsObjectId;
        const string video = "/uploads/6b1b5449c14141b41a69af98/0b9f2c1e-7a4d-4f3e-9c1a-2d5b8e6f7a10.mp4";
        const string poster = "/uploads/6b1b5449c14141b41a69af98/5d1c3a9e-2b7f-4c60-8e1d-9a4f6b2c3d11.webp";
        static BsonDocument Clip(double seconds) => new() { ["url"] = video, ["posterUrl"] = poster, ["durationSec"] = seconds };

        // Produto de hoje com vídeo (duração inteira do BSON também vale) ...
        await Db().GetCollection<BsonDocument>("products").UpdateOneAsync(
            new BsonDocument("_id", seed.Roses), new BsonDocument("$set", new BsonDocument("videos", new BsonArray { Clip(18.4), Clip(12) })));
        // ... e um rascunho como os do material da Ana: inativo, sem preço, sem estoque, com vídeo.
        var draft = Product(ObjectId.GenerateNewId(), tenantDoc["_id"].AsObjectId, "Rascunho com vídeo", "rascunho-com-video", price: 0, stock: 0, category);
        draft["isActive"] = false;
        draft["images"] = new BsonArray { poster };
        draft["videos"] = new BsonArray { Clip(25.9) };
        await Db().GetCollection<BsonDocument>("products").InsertOneAsync(draft);

        var report = await MigrateAsync(new MigrationRequest(seed.Slug));

        report.Committed.ShouldBeTrue(ReportFormatter.Format(report));
        report.Reconciled.ShouldBeTrue(ReportFormatter.Format(report));
        report.Reconciliation.ShouldContain(r => r.Check == "vídeos de produtos" && r.Source == 3 && r.Target == 3);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var tenant = new Floruna.SharedKernel.TenantId(report.TenantId);
        var roses = await db.Products.IgnoreQueryFilters().SingleAsync(p => p.Id == new Domain.Catalog.ProductId(LegacyIds.For("product", seed.Roses)));
        roses.Videos.Select(v => v.DurationMs).ShouldBe([18_400, 12_000]);
        roses.Videos[0].Url.ShouldBe(video);
        roses.Videos[0].PosterUrl.ShouldBe(poster);
        var migratedDraft = await db.Products.IgnoreQueryFilters().SingleAsync(p => p.Slug == Domain.Catalog.CatalogSlug.FromPersistence("rascunho-com-video") && p.TenantId == tenant);
        migratedDraft.IsActive.ShouldBeFalse();
        migratedDraft.PriceCents.ShouldBe(0);
        migratedDraft.Videos.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Active_product_without_price_is_still_rejected_by_the_import()
    {
        var seed = await SeedStoreAsync();
        await Db().GetCollection<BsonDocument>("products").UpdateOneAsync(
            new BsonDocument("_id", seed.Roses), new BsonDocument("$set", new BsonDocument("price", 0)));

        var blocked = await MigrateAsync(new MigrationRequest(seed.Slug));

        blocked.Committed.ShouldBeFalse();
        blocked.Rejected.ShouldContain(r => r.Contains("Buquê de Rosas", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_cash_session_and_loyalty_program_come_along_and_the_operator_closes_the_till_in_the_new_panel()
    {
        var seed = await SeedStoreAsync();
        var staff = (await Db().GetCollection<BsonDocument>("adminusers").Find(new BsonDocument("email", seed.StaffEmail)).FirstAsync())["_id"].AsObjectId;
        await Db().GetCollection<BsonDocument>("cashsessions").InsertManyAsync(
        [
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["operatorId"] = staff.ToString(), ["operatorName"] = "Dona", ["openingFloat"] = 10_000,
                ["status"] = "open", ["openedAt"] = DateTime.UtcNow.AddHours(-2), ["closedAt"] = BsonNull.Value,
                ["movements"] = new BsonArray { new BsonDocument { ["type"] = "suprimento", ["amount"] = 2_000, ["reason"] = "troco", ["at"] = DateTime.UtcNow.AddHours(-1), ["by"] = "Dona" } },
            },
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["operatorId"] = staff.ToString(), ["operatorName"] = "Dona", ["openingFloat"] = 5_000,
                ["status"] = "closed", ["openedAt"] = DateTime.UtcNow.AddDays(-1), ["closedAt"] = DateTime.UtcNow.AddDays(-1).AddHours(8),
                ["countedCash"] = 5_000, ["expectedCash"] = 5_000, ["difference"] = 0, ["movements"] = new BsonArray(),
            },
        ]);
        await Db().GetCollection<BsonDocument>("loyaltyprograms").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["enabled"] = true,
            ["cashbackPercent"] = 7.5,
            ["cashbackMinRedemption"] = 1_500,
            ["cashbackExpiryDays"] = 90,
            ["couponStackingMode"] = "best_of",
            ["maxTotalDiscountPercent"] = 30,
            ["maxCashbackPercentOfOrder"] = 20,
            ["allowCashbackWithCoupon"] = false,
            ["pointsPerBrl"] = 2,
            ["requireOptIn"] = false,
            ["pointsExpiryDays"] = 0,
            ["reviewPoints"] = new BsonDocument { ["ratingOnly"] = 5, ["withText"] = 40, ["withLongText"] = 80, ["withPhoto"] = 120, ["withPhotoAndLongText"] = 160, ["longTextMinLength"] = 50 },
            ["cashbackByCategory"] = new BsonArray { new BsonDocument { ["categoryId"] = "eventos", ["percent"] = 0 } },
            ["automation"] = new BsonDocument { ["abandonedCartPercent"] = 5, ["abandonedCartValidDays"] = 2, ["winBackPercent"] = 10, ["winBackAfterDays"] = 90, ["winBackValidDays"] = 20, ["occasionPercent"] = 0, ["occasionReminderDays"] = 5, ["occasionValidDays"] = 10 },
            ["tiers"] = new BsonArray
            {
                new BsonDocument { ["key"] = "broto", ["name"] = "Broto", ["minOrders"] = 0, ["minFlowerKinds"] = 0, ["minSpent"] = 0, ["discountPercent"] = 0, ["freeShipping"] = false },
                new BsonDocument { ["key"] = "jardim", ["name"] = "Jardim", ["minOrders"] = 5, ["minFlowerKinds"] = 3, ["minSpent"] = 50_000, ["discountPercent"] = 5, ["freeShipping"] = true },
            },
        });

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, NestSettingsKey: NestKey));

        report.Committed.ShouldBeTrue(ReportFormatter.Format(report));
        report.Reconciliation.ShouldContain(r => r.Item1 == "caixas do PDV" && r.Item2 == 2 && r.Item3 == 2);
        var login = await factory.ForStore(seed.Slug).PostAsJsonAsync("/api/v1/auth/admin/login", new { email = seed.StaffEmail, password = OldPassword });
        using var session = await login.ReadJsonAsync();
        var admin = factory.ForStore(seed.Slug, session.Data().GetProperty("accessToken").GetString());

        using (var current = await (await admin.GetAsync("/api/v1/cash-sessions/current")).ReadJsonAsync())
        {
            current.Data().ToString().ShouldContain("12000"); // fundo de troco + suprimento: o esperado continua certo
        }

        (await admin.PostAsJsonAsync("/api/v1/cash-sessions/close", new { countedCash = 12_000 })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var program = await (await admin.GetAsync("/api/v1/loyalty/program")).ReadJsonAsync();
        var text = program.Data().ToString();
        text.ShouldContain("\"cashbackPercent\":7.5");
        text.ShouldContain("Jardim");
        var migrated = program.Data().GetProperty("program");
        migrated.GetProperty("pointsPerBrl").GetInt32().ShouldBe(2);
        migrated.GetProperty("requireOptIn").GetBoolean().ShouldBeFalse();
        migrated.GetProperty("pointsExpiryDays").GetInt32().ShouldBe(0);
        migrated.GetProperty("reviewPoints").GetProperty("withPhotoAndLongText").GetInt32().ShouldBe(160);
        migrated.GetProperty("cashbackByCategory")[0].GetProperty("categoryId").GetString().ShouldBe("eventos");
        migrated.GetProperty("automation").GetProperty("winBackAfterDays").GetInt32().ShouldBe(90);
    }

    [Fact]
    public async Task Loyalty_wallets_and_ledger_come_along_and_order_keys_point_to_the_new_ids()
    {
        var seed = await SeedStoreAsync();
        var account = ObjectId.GenerateNewId();
        var future = DateTime.UtcNow.AddDays(200);
        await Db().GetCollection<BsonDocument>("loyaltyprograms").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["enabled"] = true,
            ["requireOptIn"] = true,
            ["cashbackPercent"] = 5,
            ["pointsPerBrl"] = 1,
        });
        await Db().GetCollection<BsonDocument>("loyaltyaccounts").InsertOneAsync(new BsonDocument
        {
            ["_id"] = account,
            ["tenantId"] = seed.Tenant,
            ["email"] = seed.CustomerEmail,
            ["name"] = "Cliente Fiel",
            ["optInAt"] = DateTime.UtcNow.AddDays(-30),
            ["cashbackBalance"] = 300,
            ["pointsBalance"] = 120,
            ["totalSpent"] = 10_000,
            ["ordersCount"] = 1,
            ["flowerKinds"] = new BsonArray { "buques" },
            ["tierKey"] = "semente",
            ["lastActivityAt"] = DateTime.UtcNow.AddDays(-3),
            ["createdAt"] = DateTime.UtcNow.AddDays(-30),
        });
        await Db().GetCollection<BsonDocument>("loyaltyentries").InsertManyAsync(
        [
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["accountId"] = account, ["kind"] = "cashback", ["amount"] = 500, ["remaining"] = 300, ["reason"] = "order_earned",
                ["sourceType"] = "order", ["sourceId"] = seed.PaidOrder.ToString(), ["dedupeKey"] = $"cashback:earn:{seed.PaidOrder}", ["expiresAt"] = future,
                ["description"] = "Cashback da compra", ["createdAt"] = DateTime.UtcNow.AddDays(-3),
            },
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["accountId"] = account, ["kind"] = "cashback", ["amount"] = -200, ["remaining"] = 0, ["reason"] = "redeemed",
                ["sourceType"] = "order", ["sourceId"] = "x", ["dedupeKey"] = $"cashback:redeem:{ObjectId.GenerateNewId()}", ["expiresAt"] = BsonNull.Value,
                ["description"] = "Usado no pedido", ["createdAt"] = DateTime.UtcNow.AddDays(-2),
            },
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["accountId"] = account, ["kind"] = "points", ["amount"] = 120, ["remaining"] = 120, ["reason"] = "review_approved",
                ["sourceType"] = "review", ["sourceId"] = "r1", ["dedupeKey"] = "points:review:r1", ["expiresAt"] = future,
                ["description"] = "Avaliação aprovada", ["createdAt"] = DateTime.UtcNow.AddDays(-1),
            },
        ]);
        await Db().GetCollection<BsonDocument>("orders").UpdateOneAsync(
            new BsonDocument("_id", seed.PaidOrder),
            new BsonDocument("$set", new BsonDocument { ["loyaltyAccountId"] = account, ["loyaltyAccruedAt"] = DateTime.UtcNow.AddDays(-3) }));

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, NestSettingsKey: NestKey));

        report.Committed.ShouldBeTrue(ReportFormatter.Format(report));
        report.Reconciliation.ShouldContain(r => r.Item1 == "carteiras de fidelidade" && r.Item2 == 1 && r.Item3 == 1);
        report.Reconciliation.ShouldContain(r => r.Item1 == "extrato de fidelidade" && r.Item2 == 3 && r.Item3 == 3);
        report.Warnings.ShouldNotContain(w => w.StartsWith("Carteira", StringComparison.Ordinal)); // cache do Nest bate com o razão

        var login = await factory.ForStore(seed.Slug).PostAsJsonAsync("/api/v1/auth/login", new { email = seed.CustomerEmail, password = OldPassword });
        using var session = await login.ReadJsonAsync();
        var customer = factory.ForStore(seed.Slug, session.Data().GetProperty("accessToken").GetString());
        using (var wallet = await (await customer.GetAsync("/api/v1/loyalty/me")).ReadJsonAsync())
        {
            var data = wallet.Data();
            data.GetProperty("participating").GetBoolean().ShouldBeTrue();
            data.GetProperty("account").GetProperty("cashbackBalance").GetInt64().ShouldBe(300);
            data.GetProperty("account").GetProperty("pointsBalance").GetInt64().ShouldBe(120);
            data.GetProperty("account").GetProperty("ordersCount").GetInt32().ShouldBe(1);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var orderId = new Floruna.Domain.Ordering.OrderId(LegacyIds.For("order", seed.PaidOrder));
        var order = await db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        order.LoyaltyAccountId.ShouldBe(LegacyIds.For("loyaltyaccount", account));
        order.LoyaltyAccruedAt.ShouldNotBeNull();
        (await db.LoyaltyEntries.IgnoreQueryFilters().AnyAsync(e => e.DedupeKey == $"cashback:earn:{orderId.Value}")).ShouldBeTrue();
    }

    [Fact]
    public async Task Storefront_workshops_custom_orders_and_fulfillment_come_along_and_keep_working()
    {
        var seed = await SeedStoreAsync();
        var db = Db();
        var now = DateTime.UtcNow;
        await db.GetCollection<BsonDocument>("pickuppoints").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["name"] = "Loja Centro",
            ["street"] = "Rua A",
            ["number"] = "10",
            ["complement"] = "",
            ["neighborhood"] = "Centro",
            ["city"] = "Curitiba",
            ["state"] = "PR",
            ["zipCode"] = "80000000",
            ["hours"] = "Seg–Sex 9h–18h",
            ["isActive"] = true,
            ["createdAt"] = now.AddDays(-9),
        });
        await db.GetCollection<BsonDocument>("campaigns").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["name"] = "Dia das Mães",
            ["slug"] = "dia-das-maes",
            ["published"] = true,
            ["startsAt"] = now.AddDays(-1),
            ["endsAt"] = now.AddDays(5),
            ["heroTitle"] = "Para ela",
            ["announcementText"] = "Entrega garantida",
            ["showCountdown"] = true,
            ["productIds"] = new BsonArray { seed.Roses.ToString(), "nao-e-um-id" },
            ["createdAt"] = now.AddDays(-3),
        });
        var workshop = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("events").InsertOneAsync(new BsonDocument
        {
            ["_id"] = workshop,
            ["tenantId"] = seed.Tenant,
            ["slug"] = "oficina-de-arranjos",
            ["title"] = "Oficina de arranjos",
            ["shortDescription"] = "Aprenda",
            ["description"] = "Três horas de prática",
            ["date"] = "2027-01-20",
            ["location"] = "Loja Centro",
            ["image"] = "https://cdn.exemplo/oficina.jpg",
            ["price"] = 15000,
            ["capacity"] = 10,
            ["registered"] = 1,
            ["isActive"] = true,
            ["createdAt"] = now.AddDays(-5),
        });
        await db.GetCollection<BsonDocument>("registrations").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["eventId"] = workshop,
            ["name"] = "Ana",
            ["phone"] = "41999990000",
            ["email"] = "ana@exemplo.com",
            ["createdAt"] = now.AddDays(-4),
        });
        var request = ObjectId.GenerateNewId();
        var quote = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("custom_order_requests").InsertOneAsync(new BsonDocument
        {
            ["_id"] = request,
            ["tenantId"] = seed.Tenant,
            ["customerName"] = "Bia",
            ["customerPhone"] = "41988887777",
            ["customerEmail"] = "bia@exemplo.com",
            ["occasion"] = "aniversario",
            ["containerType"] = "cesta_vime",
            ["size"] = "medio",
            ["colorPalette"] = new BsonArray { "rosa_pastel" },
            ["flowerPreferences"] = new BsonArray { "rosas" },
            ["status"] = "quoted",
            ["quotedPrice"] = 25000,
            ["adminNotes"] = "cliente antiga",
            ["createdAt"] = now.AddDays(-2),
        });
        await db.GetCollection<BsonDocument>("customquotes").InsertManyAsync(
        [
            new BsonDocument
            {
                ["_id"] = quote, ["tenantId"] = seed.Tenant, ["requestId"] = request, ["version"] = 1,
                ["lines"] = new BsonArray { new BsonDocument { ["description"] = "Cesta média", ["quantity"] = 1, ["unitPrice"] = 25000 } },
                ["total"] = 25000, ["notes"] = "", ["state"] = "published", ["validUntil"] = now.AddDays(5), ["publishedAt"] = now.AddDays(-1),
                ["responseTokenHash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("token-do-link-enviado"))), ["createdAt"] = now.AddDays(-1),
            },
            new BsonDocument
            {
                ["tenantId"] = seed.Tenant, ["requestId"] = request, ["version"] = 2, ["lines"] = new BsonArray(), ["total"] = 0, ["state"] = "draft", ["createdAt"] = now,
            },
        ]);
        var fulfillment = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("fulfillments").InsertOneAsync(new BsonDocument
        {
            ["_id"] = fulfillment,
            ["tenantId"] = seed.Tenant,
            ["orderId"] = seed.PaidOrder,
            ["method"] = "entrega",
            ["state"] = "out_for_delivery",
            ["version"] = 2,
            ["lines"] = new BsonArray { new BsonDocument { ["productId"] = seed.Roses.ToString(), ["name"] = "Buquê de Rosas", ["quantity"] = 1 } },
            ["promise"] = new BsonDocument { ["date"] = "2026-12-20", ["window"] = "manha", ["zoneName"] = "Centro", ["fee"] = 1500 },
            ["scheduledFor"] = now.AddDays(1),
            ["dispatchedAt"] = now,
            ["failureReason"] = "",
            ["createdAt"] = now.AddDays(-1),
        });
        await db.GetCollection<BsonDocument>("deliverytasks").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["fulfillmentId"] = fulfillment,
            ["orderId"] = seed.PaidOrder,
            ["state"] = "open",
            ["courier"] = "Zé",
            ["trackingCode"] = "",
            ["attempts"] = 0,
            ["createdAt"] = now,
        });
        await db.GetCollection<BsonDocument>("statetransitions").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = seed.Tenant,
            ["aggregateType"] = "fulfillment",
            ["aggregateId"] = fulfillment.ToString(),
            ["fromState"] = "scheduled",
            ["toState"] = "out_for_delivery",
            ["expectedState"] = "scheduled",
            ["idempotencyKey"] = "k-1",
            ["commandVersion"] = "state-transition/v1",
            ["actorType"] = "staff",
            ["actorId"] = "x",
            ["actorRole"] = "admin",
            ["reason"] = "",
            ["correlationId"] = "k-1",
            ["createdAt"] = now,
        });

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, NestSettingsKey: NestKey));

        report.Committed.ShouldBeTrue(ReportFormatter.Format(report));
        foreach (var check in new[] { "pontos de retirada", "campanhas", "oficinas", "inscrições em oficinas", "pedidos personalizados", "orçamentos", "execuções (expedição)", "tarefas de entrega", "histórico de transições" })
        {
            report.Reconciliation.ShouldContain(r => r.Item1 == check && r.Item2 > 0 && r.Item2 == r.Item3, check);
        }

        report.Warnings.ShouldContain(w => w.StartsWith("Campanha Dia das Mães", StringComparison.Ordinal)); // o id inválido sai com aviso

        var store = factory.ForStore(seed.Slug);
        using (var points = await (await store.GetAsync("/api/v1/pickup-points")).ReadJsonAsync())
        {
            points.Data().GetProperty("pickupPoints").EnumerateArray().ShouldHaveSingleItem().GetProperty("hours").GetString().ShouldBe("Seg–Sex 9h–18h");
        }

        using (var campaign = await (await store.GetAsync("/api/v1/campaigns/slug/dia-das-maes")).ReadJsonAsync())
        {
            campaign.Data().GetProperty("campaign").GetProperty("isActiveNow").GetBoolean().ShouldBeTrue();
            campaign.Data().GetProperty("campaign").GetProperty("productIds").EnumerateArray().ShouldHaveSingleItem().GetString().ShouldBe(LegacyIds.For("product", seed.Roses).ToString());
        }

        using (var oficina = await (await store.GetAsync("/api/v1/events/oficina-de-arranjos")).ReadJsonAsync())
        {
            oficina.Data().GetProperty("event").GetProperty("registered").GetInt32().ShouldBe(1);
        }

        // O link de resposta que o cliente recebeu do Nest continua respondendo o orçamento.
        var decision = await store.PostAsJsonAsync(
            $"/api/v1/custom-quotes/{LegacyIds.For("customquote", quote)}/decision", new { token = "token-do-link-enviado", accept = true });
        decision.StatusCode.ShouldBe(HttpStatusCode.OK, await decision.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var pg = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
        var migrated = await pg.Fulfillments.IgnoreQueryFilters().SingleAsync(f => f.Id == LegacyIds.For("fulfillment", fulfillment));
        migrated.OrderId.ShouldBe(LegacyIds.For("order", seed.PaidOrder));
        migrated.State.ShouldBe("out_for_delivery");
        migrated.Lines.ShouldHaveSingleItem().ProductId.ShouldBe(LegacyIds.For("product", seed.Roses).ToString());
        var roses = await pg.Products.IgnoreQueryFilters().SingleAsync(p => p.Id == new Floruna.Domain.Catalog.ProductId(LegacyIds.For("product", seed.Roses)));
        roses.Fiscal.IsComplete.ShouldBeTrue(); // a tributação conferida pelo contador vem junto
        roses.Fiscal.Ncm.ShouldBe("06031900");
        (await pg.DeliveryTasks.IgnoreQueryFilters().SingleAsync(t => t.FulfillmentId == migrated.Id)).Courier.ShouldBe("Zé");
        (await pg.StateTransitions.IgnoreQueryFilters().AnyAsync(t => t.AggregateId == migrated.Id.ToString() && t.ToState == "out_for_delivery")).ShouldBeTrue();
    }

    [Fact]
    public async Task Store_with_pending_orders_or_unported_data_is_not_eligible()
    {
        var pending = await SeedStoreAsync(pendingOrder: true);
        var blocked = await MigrateAsync(new MigrationRequest(pending.Slug));
        blocked.Committed.ShouldBeFalse();
        blocked.Blockers.ShouldContain(b => b.Contains("pendente", StringComparison.Ordinal));

        var loyal = await SeedStoreAsync();
        await Db().GetCollection<BsonDocument>("flowersubscriptions").InsertOneAsync(new BsonDocument { ["tenantId"] = loyal.Tenant, ["email"] = "a@b.com" });
        (await MigrateAsync(new MigrationRequest(loyal.Slug))).Blockers.ShouldContain(b => b.Contains("assinaturas", StringComparison.Ordinal));

        var forced = await MigrateAsync(new MigrationRequest(loyal.Slug, Force: true));
        forced.Committed.ShouldBeTrue();
        forced.Warnings.ShouldContain(w => w.StartsWith("FICA PARA TRÁS", StringComparison.Ordinal)); // forçar não esconde o que se perde
    }

    [Fact]
    public async Task Record_rejected_by_current_rules_blocks_the_cutover_unless_forced()
    {
        var seed = await SeedStoreAsync();
        // Produto legado sem foto: o domínio de hoje exige ao menos uma imagem.
        await Db().GetCollection<BsonDocument>("products").UpdateOneAsync(
            new BsonDocument("_id", seed.Roses), new BsonDocument("$set", new BsonDocument("images", new BsonArray())));

        var blocked = await MigrateAsync(new MigrationRequest(seed.Slug));
        blocked.Committed.ShouldBeFalse();
        blocked.Rejected.ShouldContain(r => r.Contains("Buquê de Rosas", StringComparison.Ordinal));

        var forced = await MigrateAsync(new MigrationRequest(seed.Slug, Force: true));
        forced.Committed.ShouldBeTrue(ReportFormatter.Format(forced));
        forced.Reconciled.ShouldBeTrue(); // a conferência desconta exatamente o que foi recusado (estoque inclusive)
    }

    [Fact]
    public async Task Dry_run_reports_blockers_and_still_rehearses_the_whole_import()
    {
        var seed = await SeedStoreAsync(pendingOrder: true);

        var report = await MigrateAsync(new MigrationRequest(seed.Slug, DryRun: true));

        report.Committed.ShouldBeFalse();
        report.Blockers.ShouldContain(b => b.Contains("pendente", StringComparison.Ordinal));
        report.Imported["produtos"].ShouldBe(2); // o ensaio foi até o fim mesmo com bloqueio
        report.Reconciled.ShouldBeTrue();
        ReportFormatter.Format(report).ShouldContain("NÃO elegível");
    }

    [Fact]
    public void Legacy_ids_are_deterministic_and_distinct_per_kind()
    {
        var id = ObjectId.GenerateNewId();

        LegacyIds.For("product", id).ShouldBe(LegacyIds.For("product", id));
        LegacyIds.For("product", id).ShouldNotBe(LegacyIds.For("order", id));
        LegacyIds.For("product", id).ToString()[14].ShouldBe('5'); // UUID versão 5
    }

    // ── Apoio ────────────────────────────────────────────────────────────

    private IMongoDatabase Db() => new MongoClient(_mongo.GetConnectionString()).GetDatabase("flora-lis");

    private async Task<MigrationReport> MigrateAsync(MigrationRequest request)
    {
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider;
        var migrator = new NestTenantMigrator(Db(), provider.GetRequiredService<FlorunaDbContext>(), provider.GetRequiredService<TenantContext>(),
            provider.GetRequiredService<ISecretProtector>(), TimeProvider.System);
        return await migrator.MigrateAsync(request, CancellationToken.None);
    }

    private sealed record Seed(string Slug, ObjectId Tenant, string StaffEmail, string CustomerEmail, ObjectId Roses, ObjectId PaidOrder, string AccessToken);

    /// <summary>Documentos no formato dos schemas Mongoose do Nest (nomes de campo, tipos, coleções).</summary>
    private async Task<Seed> SeedStoreAsync(bool pendingOrder = false)
    {
        var db = Db();
        var slug = $"nest-{Guid.NewGuid():N}"[..16];
        var tenant = ObjectId.GenerateNewId();
        var now = DateTime.UtcNow;
        await db.GetCollection<BsonDocument>("tenants").InsertOneAsync(new BsonDocument
        {
            ["_id"] = tenant,
            ["name"] = "Flora Migrada",
            ["slug"] = slug,
            ["status"] = "active",
            ["plan"] = "pro",
            ["referralCode"] = $"FLORA-{Guid.NewGuid():N}"[..14].ToUpperInvariant(),
            ["currency"] = "BRL",
            ["timeZone"] = "America/Sao_Paulo",
            ["defaultLocale"] = "pt-BR",
            ["supportedLocales"] = new BsonArray { "pt-BR", "en-US" },
            ["onboardingCompleted"] = true,
            ["goLiveAt"] = now.AddMonths(-6),
            ["profile"] = new BsonDocument { ["personality"] = "romantica", ["occasions"] = new BsonArray { "aniversario" }, ["goal"] = BsonNull.Value, ["region"] = "Centro" },
            ["mpPreapprovalId"] = "pre-legado",
            ["createdAt"] = now.AddYears(-1),
        });
        await db.GetCollection<BsonDocument>("billingevents").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["type"] = "subscription_activated",
            ["amountCents"] = 14_900,
            ["createdAt"] = now.AddMonths(-2),
        });
        await db.GetCollection<BsonDocument>("tenant_storage").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["usedBytes"] = 1_234_567L,
            ["initialized"] = true,
        });
        var staffEmail = $"dona@{slug}.com.br";
        var customerEmail = $"cliente@{slug}.com.br";
        await db.GetCollection<BsonDocument>("adminusers").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["name"] = "Dona",
            ["email"] = staffEmail,
            ["passwordHash"] = NestBcryptHash,
            ["role"] = "master",
            ["sessionVersion"] = 3,
        });
        var customer = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("customers").InsertOneAsync(new BsonDocument
        {
            ["_id"] = customer,
            ["tenantId"] = tenant,
            ["name"] = "Cliente Fiel",
            ["email"] = customerEmail,
            ["passwordHash"] = NestBcryptHash,
            ["phone"] = "11999990000",
        });
        var category = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("categories").InsertOneAsync(new BsonDocument
        {
            ["_id"] = category,
            ["tenantId"] = tenant,
            ["name"] = "Buquês",
            ["slug"] = "buques",
            ["description"] = "",
            ["isActive"] = true,
        });
        var roses = ObjectId.GenerateNewId();
        var lilies = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("products").InsertManyAsync(
        [
            Product(roses, tenant, "Buquê de Rosas", "buque-de-rosas", 10_000, stock: 7, category),
            Product(lilies, tenant, "Arranjo de Lírios", "arranjo-de-lirios", 15_000, stock: 5, category, variants: true),
        ]);
        await db.GetCollection<BsonDocument>("stocklots").InsertManyAsync(
        [
            new BsonDocument { ["tenantId"] = tenant, ["productId"] = roses, ["quantity"] = 3, ["initialQuantity"] = 10, ["expiresAt"] = now.AddDays(2), ["cost"] = 400 },
            new BsonDocument { ["tenantId"] = tenant, ["productId"] = roses, ["quantity"] = 6, ["initialQuantity"] = 6, ["expiresAt"] = now.AddDays(10), ["cost"] = 500 },
        ]);
        var collection = ObjectId.GenerateNewId();
        await db.GetCollection<BsonDocument>("collections").InsertOneAsync(new BsonDocument
        {
            ["_id"] = collection,
            ["tenantId"] = tenant,
            ["name"] = "Dia das Mães",
            ["slug"] = "dia-das-maes",
            ["description"] = "",
            ["isActive"] = true,
            ["startsAt"] = BsonNull.Value,
            ["endsAt"] = BsonNull.Value,
        });
        await db.GetCollection<BsonDocument>("collectionproducts").InsertOneAsync(new BsonDocument { ["tenantId"] = tenant, ["collectionId"] = collection, ["productId"] = roses, ["position"] = 0 });
        await db.GetCollection<BsonDocument>("coupons").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["code"] = "MAES10",
            ["type"] = "percent",
            ["value"] = 10,
            ["minOrder"] = 0,
            ["maxUses"] = 100,
            ["usedCount"] = 3,
            ["isActive"] = true,
            ["targetEmail"] = "",
        });
        await db.GetCollection<BsonDocument>("deliveryzones").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["name"] = "Centro",
            ["zipStart"] = 1000000,
            ["zipEnd"] = 1999999,
            ["fee"] = 1500,
            ["isActive"] = true,
        });
        await db.GetCollection<BsonDocument>("settings").InsertOneAsync(new BsonDocument
        {
            ["tenantId"] = tenant,
            ["paymentGateway"] = "mercadopago",
            ["mercadoPagoOfflineFallbackEnabled"] = true,
            ["pixKey"] = "pix@loja.com.br",
            ["pixReceiverName"] = "Flora Migrada",
            ["pixCity"] = "Sao Paulo",
            ["mercadoPagoAccessToken"] = NestEncrypt(MercadoPagoToken, $"settings.mercadoPagoAccessToken:{tenant}"),
            ["giftCardPrice"] = 790,
            ["whatsappNumber"] = "5511988887777",
            ["dailyPickProductId"] = roses.ToString(),
            ["theme"] = new BsonDocument { ["primaryColor"] = "#123456", ["tagline"] = "Flores com alma" },
            ["homeSections"] = new BsonArray
            {
                new BsonDocument { ["_id"] = ObjectId.GenerateNewId(), ["key"] = "hero", ["enabled"] = true },
                new BsonDocument { ["_id"] = ObjectId.GenerateNewId(), ["key"] = "stats", ["enabled"] = false },
            },
        });
        var paid = ObjectId.GenerateNewId();
        var accessToken = Guid.NewGuid().ToString();
        await db.GetCollection<BsonDocument>("orders").InsertManyAsync(
        [
            Order(paid, tenant, customer, roses, "entregue", "approved", accessToken, now.AddDays(-20), gatewayPaymentId: "123456789"),
            Order(ObjectId.GenerateNewId(), tenant, null, lilies, pendingOrder ? "pendente" : "cancelado", "pending", Guid.NewGuid().ToString(), now.AddDays(-5)),
        ]);
        return new Seed(slug, tenant, staffEmail, customerEmail, roses, paid, accessToken);
    }

    private static BsonDocument Product(ObjectId id, ObjectId tenant, string name, string slug, long price, int stock, ObjectId category, bool variants = false) => new()
    {
        ["_id"] = id,
        ["tenantId"] = tenant,
        ["sku"] = "",
        ["barcode"] = "",
        ["ncm"] = "06031900",
        ["origem"] = "0",
        ["cfop"] = "5102",
        ["csosn"] = "102",
        ["unidade"] = "UN",
        ["slug"] = slug,
        ["name"] = name,
        ["shortDescription"] = "Flores frescas do dia",
        ["description"] = "Montado na hora com flores da estação.",
        ["category"] = "buques",
        ["categoryIds"] = new BsonArray { category },
        ["price"] = price,
        ["discountPrice"] = BsonNull.Value,
        ["cost"] = 400,
        ["images"] = new BsonArray { "https://cdn.test/flor.webp" },
        ["stock"] = stock,
        ["lowStockThreshold"] = 2,
        ["isActive"] = true,
        ["isFeatured"] = false,
        ["variants"] = variants
            ? new BsonArray { new BsonDocument { ["id"] = $"var_{Guid.NewGuid():N}"[..28], ["label"] = "P", ["price"] = price, ["isActive"] = true }, new BsonDocument { ["id"] = "legado-g", ["label"] = "G", ["price"] = price + 5_000, ["isActive"] = true } }
            : new BsonArray(),
        ["createdAt"] = DateTime.UtcNow.AddMonths(-6),
        ["updatedAt"] = DateTime.UtcNow.AddMonths(-1),
    };

    private static BsonDocument Order(ObjectId id, ObjectId tenant, ObjectId? customer, ObjectId product, string status, string paymentStatus, string accessToken, DateTime created, string? gatewayPaymentId = null) => new()
    {
        ["_id"] = id,
        ["tenantId"] = tenant,
        ["items"] = new BsonArray
        {
            new BsonDocument { ["productId"] = product.ToString(), ["name"] = "Buquê", ["variantLabel"] = BsonNull.Value, ["unitPrice"] = 10_000, ["unitCost"] = 400, ["quantity"] = 2 },
        },
        ["subtotal"] = 20_000,
        ["discount"] = 0,
        ["deliveryFee"] = 1_500,
        ["giftCardFee"] = 0,
        ["total"] = 21_500,
        ["customerName"] = "Cliente Fiel",
        ["customerPhone"] = "(11) 99999-0000",
        ["customerEmail"] = "cliente@fiel.com.br",
        ["customerId"] = customer.HasValue ? customer.Value : BsonNull.Value,
        ["deliveryMethod"] = "entrega",
        ["address"] = new BsonDocument
        {
            ["recipientName"] = "Mãe",
            ["street"] = "Rua das Flores",
            ["number"] = "10",
            ["complement"] = "",
            ["neighborhood"] = "Centro",
            ["city"] = "São Paulo",
            ["state"] = "SP",
            ["zipCode"] = "01001-000",
            ["deliveryNotes"] = "",
        },
        ["deliveryDate"] = created.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        ["deliveryTimeWindow"] = "tarde",
        ["paymentMethod"] = "pix",
        ["substitutionMode"] = "ask_me",
        ["origin"] = "online",
        ["status"] = status,
        ["paymentStatus"] = paymentStatus,
        ["paymentRail"] = gatewayPaymentId is null ? "pix_offline" : "mercadopago",
        ["gatewayPaymentId"] = gatewayPaymentId is null ? BsonNull.Value : gatewayPaymentId,
        ["paymentInitializationStatus"] = "ready",
        ["refundStatus"] = "not_required",
        ["refundedAmount"] = 0,
        ["accessToken"] = accessToken,
        ["pixCode"] = "000201...",
        ["createdAt"] = created,
        ["updatedAt"] = created.AddDays(1),
    };

    /// <summary>Cifra como o SecretEncryptionService do Nest: enc:v1:&lt;key-id&gt;:&lt;iv&gt;:&lt;tag&gt;:&lt;cifrado&gt;.</summary>
    private static string NestEncrypt(string plaintext, string context)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(NestKey, 16))
        {
            aes.Encrypt(iv, data, cipher, tag, Encoding.UTF8.GetBytes(context));
        }

        static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var keyId = Convert.ToHexStringLower(SHA256.HashData(NestKey))[..16];
        return $"enc:v1:{keyId}:{B64Url(iv)}:{B64Url(tag)}:{B64Url(cipher)}";
    }
}
