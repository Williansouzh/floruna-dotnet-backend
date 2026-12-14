using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Domain.Platform;

namespace Floruna.Api.IntegrationTests;

/// <summary>Frete nacional, Fase 1a: peso e medidas no produto e a configuração de origem/embalagem da loja (plano Profissional em diante).</summary>
[Collection(ApiCollection.Name)]
public sealed class ShippingSettingsTests(FlorunaApiFactory factory)
{
    private static object Settings(bool enabled = true, string document = "11.222.333/0001-81", string zip = "01001-000") => new
    {
        enabled,
        originZip = zip,
        senderName = "Flor de Lírios",
        senderEmail = "oi@flordelirios.test",
        senderPhone = "(11) 99999-0000",
        senderDocument = document,
        street = "Rua das Flores",
        number = "100",
        neighborhood = "Centro",
        city = "São Paulo",
        state = "sp",
        extraProductionDays = 2,
        defaultPackage = new { weightGrams = 800, heightCm = 30, widthCm = 20, lengthCm = 10 },
        enabledServices = new[] { "1", "2" },
        fallbackMode = "message",
        fallbackMessage = "Combinamos o frete pelo WhatsApp.",
        localZonePriority = "local_only",
    };

    [Theory]
    [InlineData(TenantPlan.Free)]
    [InlineData(TenantPlan.Essential)]
    public async Task Plans_below_professional_cannot_use_shipping(TenantPlan plan)
    {
        var store = await factory.CreateStoreOnPlanAsync(plan);

        var read = await store.Admin.GetAsync("/api/v1/shipping/settings");
        var write = await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings());

        read.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        write.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var error = await write.ReadJsonAsync();
        error.ErrorBody().GetProperty("code").GetString().ShouldBe("PLAN_UPGRADE_REQUIRED");
    }

    [Fact]
    public async Task Staff_without_admin_role_cannot_read_the_settings()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        (await (await store.StaffAsync("caixa")).GetAsync("/api/v1/shipping/settings")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_store_that_never_configured_sees_a_blank_form_and_what_is_missing()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        var response = await store.Admin.GetAsync("/api/v1/shipping/settings");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.ReadJsonAsync();
        var data = body.Data();
        data.GetProperty("settings").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        data.GetProperty("settings").GetProperty("fallbackMode").GetString().ShouldBe("flat_rate");
        data.GetProperty("readiness").GetArrayLength().ShouldBe(5);
    }

    [Fact]
    public async Task Complete_settings_are_saved_normalized_and_read_back_and_a_second_save_updates_the_same_row()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        var saved = await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings());
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(zip: "20040-020"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var body = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync();
        var settings = body.Data().GetProperty("settings");
        settings.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        settings.GetProperty("originZip").GetString().ShouldBe("20040020");
        settings.GetProperty("senderDocument").GetString().ShouldBe("11222333000181");
        settings.GetProperty("senderPhone").GetString().ShouldBe("11999990000");
        settings.GetProperty("state").GetString().ShouldBe("SP");
        settings.GetProperty("extraProductionDays").GetInt32().ShouldBe(2);
        settings.GetProperty("defaultPackage").GetProperty("weightGrams").GetInt32().ShouldBe(800);
        settings.GetProperty("fallbackMode").GetString().ShouldBe("message");
        settings.GetProperty("localZonePriority").GetString().ShouldBe("local_only");
        settings.GetProperty("enabledServices").GetArrayLength().ShouldBe(2);
        body.Data().GetProperty("readiness").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Enabling_with_missing_data_is_refused_and_the_store_stays_disabled_with_the_data_kept()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        var refused = await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(zip: string.Empty));

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var error = await refused.ReadJsonAsync())
        {
            error.ErrorBody().GetProperty("code").GetString().ShouldBe("SHIPPING_INCOMPLETE");
        }

        using var body = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync();
        body.Data().GetProperty("settings").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        body.Data().GetProperty("settings").GetProperty("senderName").GetString().ShouldBe("Flor de Lírios");
    }

    [Fact]
    public async Task Invalid_input_is_refused_and_nothing_is_saved()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);

        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(document: "123.456.789-00"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings(zip: "123"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", new { enabled = false, fallbackMode = "nope" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync("/api/v1/shipping/settings", new { enabled = false, defaultPackage = new { weightGrams = 500 } })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var body = await (await store.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync();
        body.Data().GetProperty("settings").GetProperty("updatedAt").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Settings_of_one_store_are_invisible_to_another()
    {
        var first = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        var second = await factory.CreateStoreOnPlanAsync(TenantPlan.Pro);
        (await first.Admin.PutAsJsonAsync("/api/v1/shipping/settings", Settings())).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var body = await (await second.Admin.GetAsync("/api/v1/shipping/settings")).ReadJsonAsync();

        body.Data().GetProperty("settings").GetProperty("senderName").GetString().ShouldBe(string.Empty);
    }

    [Fact]
    public async Task Product_weight_and_size_round_trip_partial_updates_keep_them_and_null_clears_them()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Essential); // o cadastro do produto vale em qualquer plano
        var id = await store.ProductAsync();

        using (var blank = await (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { isFeatured = false })).ReadJsonAsync())
        {
            blank.Data().GetProperty("product").GetProperty("weightGrams").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        }

        var set = await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = 650, heightCm = 25, widthCm = 18, lengthCm = 12 });
        set.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var body = await set.ReadJsonAsync())
        {
            var product = body.Data().GetProperty("product");
            product.GetProperty("weightGrams").GetInt32().ShouldBe(650);
            product.GetProperty("heightCm").GetInt32().ShouldBe(25);
            product.GetProperty("widthCm").GetInt32().ShouldBe(18);
            product.GetProperty("lengthCm").GetInt32().ShouldBe(12);
        }

        // Atualizar outro campo não zera as medidas; mudar só o peso mantém as medidas.
        (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { name = "Buquê renomeado" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var body = await (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = 700 })).ReadJsonAsync())
        {
            var product = body.Data().GetProperty("product");
            product.GetProperty("weightGrams").GetInt32().ShouldBe(700);
            product.GetProperty("lengthCm").GetInt32().ShouldBe(12);
        }

        // Valor fora do limite e conjunto parcial são recusados.
        (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = 31_000 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { heightCm = (int?)null })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Limpar tudo de uma vez volta ao fallback da embalagem padrão.
        var cleared = await store.Admin.PutAsJsonAsync($"/api/v1/products/{id}", new { weightGrams = (int?)null, heightCm = (int?)null, widthCm = (int?)null, lengthCm = (int?)null });
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var final = await cleared.ReadJsonAsync();
        final.Data().GetProperty("product").GetProperty("weightGrams").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }
}
