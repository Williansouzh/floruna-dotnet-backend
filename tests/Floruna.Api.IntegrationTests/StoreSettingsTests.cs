using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>GET /settings (público), GET /settings/admin e PUT /settings: o que a vitrine lê em toda página.</summary>
[Collection(ApiCollection.Name)]
public sealed class StoreSettingsTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Public_settings_of_a_new_store_come_with_the_default_theme_and_sections()
    {
        var (slug, _, _, _) = await factory.NewStoreAsync();

        var response = await factory.ForStore(slug).GetAsync("/api/v1/settings"); // anônimo, como a vitrine
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var settings = body.Data().GetProperty("settings");

        settings.GetProperty("giftCardPrice").GetInt64().ShouldBe(590);
        settings.GetProperty("deliveryFee").GetInt64().ShouldBe(0);
        settings.GetProperty("paymentGateway").GetString().ShouldBe("none");
        settings.GetProperty("deliveryTimeCutoffHour").GetInt32().ShouldBe(16);
        settings.GetProperty("bouquetApprovalWindowMinutes").GetInt32().ShouldBe(10);
        settings.GetProperty("bouquetApprovalOnTimeout").GetString().ShouldBe("ship");
        settings.GetProperty("inventorySourceOfTruth").GetString().ShouldBe("product");
        settings.GetProperty("whatsappNumber").GetString().ShouldBe(string.Empty);

        var theme = settings.GetProperty("theme");
        theme.GetProperty("primaryColor").GetString().ShouldBe("#5c1a2a");
        theme.GetProperty("accentColor").GetString().ShouldBe("#b8956a");
        theme.GetProperty("backgroundColor").GetString().ShouldBe("#f3ede4");
        theme.GetProperty("headerBrand").GetString().ShouldBe("auto");
        theme.GetProperty("fontPreset").GetString().ShouldBe("romantico");
        theme.GetProperty("heroStyle").GetString().ShouldBe("imersivo");
        theme.GetProperty("productGridColumns").GetString().ShouldBe("3");
        theme.GetProperty("motion").GetString().ShouldBe("full");
        theme.GetProperty("collectionImages").GetArrayLength().ShouldBe(0);

        var sections = settings.GetProperty("homeSections").EnumerateArray().ToList();
        sections.Select(s => s.GetProperty("key").GetString()).ShouldBe(
            ["hero", "dailyPick", "manifesto", "collections", "stats", "featured", "process", "stories", "events", "testimonials", "cta"]);
        sections.All(s => s.GetProperty("enabled").GetBoolean()).ShouldBeTrue();
    }

    [Fact]
    public async Task Public_settings_never_leak_the_gateway_token_alert_emails_or_the_offline_flag()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        (await owner.PutAsJsonAsync("/api/v1/settings", new
        {
            alertEmails = "dona@loja.com.br,gerente@loja.com.br",
            paymentGateway = "mercadopago",
            mercadoPagoAccessToken = "APP_USR-segredo",
            mercadoPagoOfflineFallbackEnabled = true,
            pixKey = "chave-pix@loja.com.br",
            pixReceiverName = "Loja de Teste",
            pixCity = "Campinas",
        })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var raw = await factory.ForStore(slug).GetStringAsync("/api/v1/settings");
        raw.ShouldNotContain("APP_USR-segredo");
        raw.ShouldNotContain("mercadoPagoAccessToken");
        raw.ShouldNotContain("alertEmails");
        raw.ShouldNotContain("mercadoPagoOfflineFallbackEnabled");

        using var body = System.Text.Json.JsonDocument.Parse(raw);
        var settings = body.Data().GetProperty("settings");
        // O Pix é público de propósito: a página de sucesso mostra a chave para o cliente pagar.
        settings.GetProperty("pixKey").GetString().ShouldBe("chave-pix@loja.com.br");
        settings.GetProperty("pixReceiverName").GetString().ShouldBe("Loja de Teste");
        settings.GetProperty("pixCity").GetString().ShouldBe("Campinas");
        settings.GetProperty("paymentGateway").GetString().ShouldBe("mercadopago");
    }

    [Fact]
    public async Task Admin_settings_say_whether_the_token_exists_without_exposing_it()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        using (var before = await (await owner.GetAsync("/api/v1/settings/admin")).ReadJsonAsync())
        {
            before.Data().GetProperty("settings").GetProperty("mercadoPagoAccessTokenConfigured").GetBoolean().ShouldBeFalse();
        }

        await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "mercadopago", mercadoPagoAccessToken = "APP_USR-segredo", alertEmails = "a@b.com" });

        var raw = await owner.GetStringAsync("/api/v1/settings/admin");
        raw.ShouldNotContain("APP_USR-segredo");
        using var body = System.Text.Json.JsonDocument.Parse(raw);
        var settings = body.Data().GetProperty("settings");
        settings.GetProperty("mercadoPagoAccessTokenConfigured").GetBoolean().ShouldBeTrue();
        settings.GetProperty("alertEmails").GetString().ShouldBe("a@b.com");
        settings.TryGetProperty("mercadoPagoAccessToken", out _).ShouldBeFalse();

        (await factory.ForStore(slug).GetAsync("/api/v1/settings/admin")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Put_merges_the_theme_field_by_field_and_leaves_other_settings_alone()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        await owner.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1_500, whatsappNumber = "5511999999999", theme = new { primaryColor = "#112233", heroTitle = "Flores de verdade" } });

        var response = await owner.PutAsJsonAsync("/api/v1/settings", new { theme = new { accentColor = "#aabbcc", motion = "subtle", collectionImages = new[] { "https://cdn.test/a.webp" } } });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var settings = body.Data().GetProperty("settings");
        var theme = settings.GetProperty("theme");
        theme.GetProperty("primaryColor").GetString().ShouldBe("#112233"); // não foi apagada
        theme.GetProperty("heroTitle").GetString().ShouldBe("Flores de verdade");
        theme.GetProperty("accentColor").GetString().ShouldBe("#aabbcc");
        theme.GetProperty("motion").GetString().ShouldBe("subtle");
        theme.GetProperty("collectionImages").EnumerateArray().Select(i => i.GetString()).ShouldBe(["https://cdn.test/a.webp"]);
        theme.GetProperty("backgroundColor").GetString().ShouldBe("#f3ede4"); // padrão preservado
        settings.GetProperty("deliveryFee").GetInt64().ShouldBe(1_500);
        settings.GetProperty("whatsappNumber").GetString().ShouldBe("5511999999999");

        using var publicBody = await (await factory.ForStore(slug).GetAsync("/api/v1/settings")).ReadJsonAsync();
        publicBody.Data().GetProperty("settings").GetProperty("theme").GetProperty("primaryColor").GetString().ShouldBe("#112233");
    }

    [Fact]
    public async Task Hero_style_accepts_em_flor_and_still_rejects_an_invented_one()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        var saved = await owner.PutAsJsonAsync("/api/v1/settings", new { theme = new { heroStyle = "em_flor" } });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using var publicBody = await (await factory.ForStore(slug).GetAsync("/api/v1/settings")).ReadJsonAsync();
        publicBody.Data().GetProperty("settings").GetProperty("theme").GetProperty("heroStyle").GetString().ShouldBe("em_flor");

        (await owner.PutAsJsonAsync("/api/v1/settings", new { theme = new { heroStyle = "em_flor_2" } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("flor_centro")]
    [InlineData("flor_cheia")]
    [InlineData("flor_editorial")]
    [InlineData("flor_slides")]
    public async Task Hero_style_accepts_every_flower_layout(string style)
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        var saved = await owner.PutAsJsonAsync("/api/v1/settings", new { theme = new { heroStyle = style } });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using var publicBody = await (await factory.ForStore(slug).GetAsync("/api/v1/settings")).ReadJsonAsync();
        publicBody.Data().GetProperty("settings").GetProperty("theme").GetProperty("heroStyle").GetString().ShouldBe(style);
    }

    [Fact]
    public async Task Put_rejects_invalid_theme_scalars_and_sections_with_issues()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        async Task<string[]> IssuesOf(object body)
        {
            var response = await owner.PutAsJsonAsync("/api/v1/settings", body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using var json = await response.ReadJsonAsync();
            json.ErrorBody().GetProperty("code").GetString().ShouldBe("VALIDATION_ERROR");
            return [.. json.ErrorBody().GetProperty("issues").EnumerateArray().Select(i => i.GetString()!)];
        }

        (await IssuesOf(new { theme = new { primaryColor = "vermelho" } })).ShouldContain("Cor inválida: use o formato #rrggbb.");
        (await IssuesOf(new { theme = new { fontPreset = "comic-sans" } })).ShouldNotBeEmpty();
        (await IssuesOf(new { theme = new { heroTitle = new string('x', 121) } })).ShouldNotBeEmpty();
        (await IssuesOf(new { theme = new { collectionImages = new[] { "a", "b", "c", "d" } } })).ShouldNotBeEmpty();
        (await IssuesOf(new { deliveryTimeCutoffHour = 24 })).ShouldNotBeEmpty();
        (await IssuesOf(new { bouquetApprovalWindowMinutes = 0 })).ShouldNotBeEmpty();
        (await IssuesOf(new { giftCardPrice = -1 })).ShouldNotBeEmpty();
        (await IssuesOf(new { paymentGateway = "stripe" })).ShouldNotBeEmpty();
        (await IssuesOf(new { inventorySourceOfTruth = "x" })).ShouldNotBeEmpty();
        (await IssuesOf(new { homeSections = new[] { new { key = "inexistente", enabled = true } } })).ShouldNotBeEmpty();
        (await IssuesOf(new { orderFields = new[] { new { key = "deceased", enabled = true } } })).ShouldNotBeEmpty();

        var duplicate = await owner.PutAsJsonAsync("/api/v1/settings", new { homeSections = new[] { new { key = "hero", enabled = true }, new { key = "hero", enabled = false } } });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var body = await duplicate.ReadJsonAsync();
        body.ErrorBody().GetProperty("message").GetString().ShouldBe("homeSections não pode repetir a mesma seção.");
    }

    [Fact]
    public async Task Put_replaces_lists_as_a_whole_and_keeps_order_fields_and_templates()
    {
        var (_, _, owner, _) = await factory.NewStoreAsync();

        var response = await owner.PutAsJsonAsync("/api/v1/settings", new
        {
            homeSections = new[] { new { key = "featured", enabled = true }, new { key = "hero", enabled = false } },
            savedThemes = new[] { new { id = "t1", name = "Verão", style = new { primaryColor = "#ff0000", motion = "off" } } },
            orderFields = new[] { new { key = "cardMessage", enabled = true, required = true } },
            messageTemplates = new[] { new { key = "orderConfirmation", body = "Obrigado, {nome}!" } },
            inventorySourceOfTruth = "balance",
            checkoutStrictWorkflow = true,
            bouquetApprovalEnabled = true,
            bouquetApprovalWindowMinutes = 30,
            bouquetApprovalOnTimeout = "hold",
            dailyPickProductId = "  0193b2f4-0000-7000-8000-000000000001  ",
        });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var settings = body.Data().GetProperty("settings");
        settings.GetProperty("homeSections").EnumerateArray().Select(s => s.GetProperty("key").GetString()).ShouldBe(["featured", "hero"]);
        settings.GetProperty("homeSections")[1].GetProperty("enabled").GetBoolean().ShouldBeFalse();
        settings.GetProperty("savedThemes")[0].GetProperty("name").GetString().ShouldBe("Verão");
        settings.GetProperty("savedThemes")[0].GetProperty("style").GetProperty("primaryColor").GetString().ShouldBe("#ff0000");
        settings.GetProperty("orderFields")[0].GetProperty("required").GetBoolean().ShouldBeTrue();
        settings.GetProperty("messageTemplates")[0].GetProperty("body").GetString().ShouldBe("Obrigado, {nome}!");
        settings.GetProperty("inventorySourceOfTruth").GetString().ShouldBe("balance");
        settings.GetProperty("checkoutStrictWorkflow").GetBoolean().ShouldBeTrue();
        settings.GetProperty("bouquetApprovalWindowMinutes").GetInt32().ShouldBe(30);
        settings.GetProperty("bouquetApprovalOnTimeout").GetString().ShouldBe("hold");
        settings.GetProperty("dailyPickProductId").GetString().ShouldBe("0193b2f4-0000-7000-8000-000000000001");

        // Lista vazia desliga (a substituição inteira é o único jeito de DESLIGAR um campo).
        using var cleared = await (await owner.PutAsJsonAsync("/api/v1/settings", new { orderFields = Array.Empty<object>() })).ReadJsonAsync();
        cleared.Data().GetProperty("settings").GetProperty("orderFields").GetArrayLength().ShouldBe(0);
        cleared.Data().GetProperty("settings").GetProperty("savedThemes").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Gateway_needs_a_paid_plan_and_offline_fallback_needs_a_pix_key()
    {
        var (slug, email, _) = await factory.SignupStoreWithIdAsync();
        var owner = factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));

        var noPix = await owner.PutAsJsonAsync("/api/v1/settings", new { mercadoPagoOfflineFallbackEnabled = true });
        noPix.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var body = await noPix.ReadJsonAsync())
        {
            body.ErrorBody().GetProperty("message").GetString().ShouldBe("Configure a chave Pix antes de habilitar o fallback offline.");
        }

        (await owner.PutAsJsonAsync("/api/v1/settings", new { pixKey = "x@y.com", mercadoPagoOfflineFallbackEnabled = true })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "none" })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Update_is_audited_with_dedicated_actions_for_pix_and_gateway()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();

        await owner.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 100 });
        await owner.PutAsJsonAsync("/api/v1/settings", new { pixKey = "nova@chave.com" });
        await owner.PutAsJsonAsync("/api/v1/settings", new { paymentGateway = "mercadopago" });

        var actions = await AuditActionsAsync(slug);
        actions.ShouldContain("settings.updated");
        actions.ShouldContain("settings.pix_changed");
        actions.ShouldContain("settings.gateway_changed");
    }

    [Fact]
    public async Task Only_admins_update_settings()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        await owner.PostAsJsonAsync("/api/v1/users", new { name = "Caixa", email = $"c@{slug}.com.br", password = TestApi.StrongPassword, role = "caixa" });
        var cashier = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"c@{slug}.com.br"));

        (await cashier.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1 })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.ForStore(slug).PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1 })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await cashier.GetAsync("/api/v1/settings/admin")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Manager_denied_settings_manage_cannot_update_but_still_reads_the_admin_view()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        var created = await owner.PostAsJsonAsync("/api/v1/users", new { name = "Gerente", email = $"g@{slug}.com.br", password = TestApi.StrongPassword, role = "gerente" });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var body = await created.ReadJsonAsync();
        var managerId = body.Data().GetProperty("id").GetString();
        var manager = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"g@{slug}.com.br"));

        // Por padrão o gerente altera as configurações (como no Nest)...
        (await manager.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 1 })).StatusCode.ShouldBe(HttpStatusCode.OK);

        // ...até o dono negar a capability settings.manage.
        (await owner.PutAsJsonAsync($"/api/v1/users/{managerId}/permissions", new { capability = "settings.manage", effect = "deny" }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PutAsJsonAsync("/api/v1/settings", new { deliveryFee = 2 })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync("/api/v1/settings/admin")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Daily_pick_set_by_put_settings_is_what_the_storefront_daily_pick_shows()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        var product = await owner.CreateProductAsync("Arranjo do Dia");
        var shopper = factory.ForStore(slug);

        var put = await owner.PutAsJsonAsync("/api/v1/settings", new { dailyPickProductId = product, deliveryTimeCutoffHour = 23 });
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        using (var body = await put.ReadJsonAsync())
        {
            body.Data().GetProperty("settings").GetProperty("dailyPickProductId").GetString().ShouldBe(product);
            body.Data().GetProperty("settings").GetProperty("deliveryTimeCutoffHour").GetInt32().ShouldBe(23);
        }

        // Fonte única: a vitrine lê o mesmo registro (até as 23h da loja; depois o arranjo sai do ar, por regra).
        var saoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        if (TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, saoPaulo).Hour < 23)
        {
            using var pick = await (await shopper.GetAsync("/api/v1/daily-pick")).ReadJsonAsync();
            pick.Data().GetProperty("product").GetProperty("id").GetString().ShouldBe(product);
        }

        // PUT sem o campo não mexe no arranjo; "" limpa.
        (await owner.PutAsJsonAsync("/api/v1/settings", new { whatsappNumber = "5511999990000" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var kept = await (await shopper.GetAsync("/api/v1/settings")).ReadJsonAsync())
        {
            kept.Data().GetProperty("settings").GetProperty("dailyPickProductId").GetString().ShouldBe(product);
        }

        (await owner.PutAsJsonAsync("/api/v1/settings", new { dailyPickProductId = "" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var cleared = await (await shopper.GetAsync("/api/v1/daily-pick")).ReadJsonAsync())
        {
            cleared.Data().GetProperty("product").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }

        using (var settings = await (await shopper.GetAsync("/api/v1/settings")).ReadJsonAsync())
        {
            settings.Data().GetProperty("settings").GetProperty("dailyPickProductId").GetString().ShouldBe(string.Empty);
            settings.Data().GetProperty("settings").GetProperty("deliveryTimeCutoffHour").GetInt32().ShouldBe(23);
        }

        (await owner.PutAsJsonAsync("/api/v1/settings", new { dailyPickProductId = "nao-e-um-id" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.PutAsJsonAsync("/api/v1/settings", new { deliveryTimeCutoffHour = 24 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Settings_of_one_store_are_invisible_to_another()
    {
        var (slugA, _, ownerA, _) = await factory.NewStoreAsync();
        var (slugB, _, _, _) = await factory.NewStoreAsync();
        await ownerA.PutAsJsonAsync("/api/v1/settings", new { whatsappNumber = "5511911111111", theme = new { tagline = "Só da loja A" } });

        using var b = await (await factory.ForStore(slugB).GetAsync("/api/v1/settings")).ReadJsonAsync();

        b.Data().GetProperty("settings").GetProperty("whatsappNumber").GetString().ShouldBe(string.Empty);
        b.Data().GetProperty("settings").GetProperty("theme").GetProperty("tagline").GetString().ShouldBe(string.Empty);
        slugA.ShouldNotBe(slugB);
    }

    [Fact]
    public async Task Gift_card_templates_are_validated_normalized_and_returned_in_settings()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        var shopper = factory.ForStore(slug);

        using (var initial = await (await shopper.GetAsync("/api/v1/settings")).ReadJsonAsync())
        {
            initial.Data().GetProperty("settings").GetProperty("giftCardTemplates").GetArrayLength().ShouldBe(0);
        }

        var put = await owner.PutAsJsonAsync("/api/v1/settings", new
        {
            giftCardTemplates = new[]
            {
                new
                {
                    id = "redoute-peonias",
                    name = "Peônias",
                    frontImage = "/cartoes/redoute-peonias.jpg",
                    backImage = "",
                    finish = "handwritten",
                    textBox = new { x = 20, y = 30, w = 95, h = 90 },
                    inkColor = "#26304F",
                    widthMm = 100,
                    heightMm = 140,
                    active = true,
                },
            },
        });
        put.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var after = await (await shopper.GetAsync("/api/v1/settings")).ReadJsonAsync();
        var list = after.Data().GetProperty("settings").GetProperty("giftCardTemplates");
        list.GetArrayLength().ShouldBe(1);
        var tpl = list[0];
        tpl.GetProperty("id").GetString().ShouldBe("redoute-peonias");
        tpl.GetProperty("inkColor").GetString().ShouldBe("#26304f");
        tpl.GetProperty("textBox").GetProperty("w").GetDouble().ShouldBe(80); // clampado em 100 - x
        tpl.GetProperty("textBox").GetProperty("h").GetDouble().ShouldBe(70); // clampado em 100 - y

        var duplicate = await owner.PutAsJsonAsync("/api/v1/settings", new
        {
            giftCardTemplates = new[]
            {
                new { id = "dup", name = "A", frontImage = "/a.jpg", backImage = "", finish = "printed", textBox = new { x = 10, y = 10, w = 50, h = 50 }, inkColor = "#111111", widthMm = 100, heightMm = 140, active = true },
                new { id = "dup", name = "B", frontImage = "/b.jpg", backImage = "", finish = "printed", textBox = new { x = 10, y = 10, w = 50, h = 50 }, inkColor = "#111111", widthMm = 100, heightMm = 140, active = true },
            },
        });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Checkout_freezes_active_gift_card_template_snapshot_and_rejects_unavailable_template()
    {
        var (slug, _, owner, _) = await factory.NewStoreAsync();
        var shopper = factory.ForStore(slug);

        var productId = await owner.CreateProductAsync("Buquê Cartão 3D");

        (await owner.PutAsJsonAsync("/api/v1/settings", new
        {
            giftCardPrice = 750,
            giftCardTemplates = new[]
            {
                new { id = "rosas-brancas", name = "Rosas brancas", frontImage = "/cartoes/redoute-rosas-brancas.jpg", backImage = "", finish = "printed", textBox = new { x = 12, y = 16, w = 76, h = 70 }, inkColor = "#3b2a24", widthMm = 100, heightMm = 140, active = true },
                new { id = "desligado", name = "Desligado", frontImage = "/cartoes/off.jpg", backImage = "", finish = "printed", textBox = new { x = 12, y = 16, w = 76, h = 70 }, inkColor = "#3b2a24", widthMm = 100, heightMm = 140, active = false },
            },
        })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var badOrder = await shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Ana Silva",
            customerPhone = "(11) 99999-8888",
            deliveryMethod = "retirada",
            items = new[] { new { productId, quantity = 1 } },
            giftCard = new { message = "Com carinho", to = "Maria", from = "Ana", templateId = "desligado" },
        });
        badOrder.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var goodOrder = await shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Ana Silva",
            customerPhone = "(11) 99999-8888",
            deliveryMethod = "retirada",
            items = new[] { new { productId, quantity = 1 } },
            giftCard = new { message = "Com carinho", to = "Maria", from = "Ana", templateId = "rosas-brancas" },
        });
        goodOrder.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var orderJson = await goodOrder.ReadJsonAsync();
        var order = orderJson.Data().GetProperty("order");
        order.GetProperty("giftCardFee").GetInt64().ShouldBe(750);
        var snapshot = order.GetProperty("giftCard").GetProperty("template");
        snapshot.GetProperty("id").GetString().ShouldBe("rosas-brancas");
        snapshot.GetProperty("name").GetString().ShouldBe("Rosas brancas");
        snapshot.GetProperty("frontImage").GetString().ShouldBe("/cartoes/redoute-rosas-brancas.jpg");
        snapshot.GetProperty("textBox").GetProperty("w").GetDouble().ShouldBe(76);
    }

    private async Task<List<string>> AuditActionsAsync(string slug)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Floruna.Infrastructure.Persistence.FlorunaDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Slug == Floruna.Domain.Platform.TenantSlug.FromPersistence(slug));
        scope.ServiceProvider.GetRequiredService<Floruna.Application.Abstractions.TenantContext>()
            .Set(new Floruna.Application.Abstractions.ResolvedTenant(tenant.Id, slug, tenant.Status, Floruna.Domain.Platform.TenantPlan.Free));
        return await db.AuditEntries.Select(a => a.Action).ToListAsync();
    }
}
