using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Traduções da plataforma: leitura pública, escrita só do superadmin.</summary>
[Collection(ApiCollection.Name)]
public sealed class I18nTests(FlorunaApiFactory factory)
{
    // As traduções são globais (sem loja): cada teste usa uma chave própria para não depender do banco compartilhado.
    private static string NewKey(string prefix = "admin") => $"{prefix}.teste.{Guid.NewGuid():N}";

    [Fact]
    public async Task Superadmin_publishes_and_the_public_endpoint_serves_it_then_removal_restores_the_baseline()
    {
        var admin = await factory.NewSuperAdminAsync();
        var key = NewKey();

        var put = await admin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "en-US", key, value = "Orders {count}", baselineHash = "abc123" });
        put.StatusCode.ShouldBe(HttpStatusCode.NoContent, await put.Content.ReadAsStringAsync());

        // Público: sem token, em qualquer loja.
        var store = await factory.SignupStoreAsync();
        var anonymous = factory.ForStore(store.Slug);
        using (var read = await (await anonymous.GetAsync("/api/v1/i18n/overrides?locale=en-US")).ReadJsonAsync())
        {
            read.Data().GetProperty("messages").GetProperty(key).GetString().ShouldBe("Orders {count}");
        }

        // Upsert substitui (uma por chave/idioma).
        (await admin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "en-US", key, value = "Orders ({count})", baselineHash = "def456" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        using (var managed = await (await admin.GetAsync("/api/v1/i18n/overrides/managed?locale=en-US")).ReadJsonAsync())
        {
            var mine = managed.Data().GetProperty("overrides").EnumerateArray().Where(o => o.GetProperty("key").GetString() == key).ToList();
            mine.Count.ShouldBe(1);
            mine[0].GetProperty("value").GetString().ShouldBe("Orders ({count})");
            mine[0].GetProperty("baselineHash").GetString().ShouldBe("def456");
            mine[0].GetProperty("locale").GetString().ShouldBe("en-US");
        }

        (await admin.DeleteAsync($"/api/v1/i18n/overrides/en-US/{key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        using var after = await (await anonymous.GetAsync("/api/v1/i18n/overrides?locale=en-US")).ReadJsonAsync();
        after.Data().GetProperty("messages").TryGetProperty(key, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Api_prefixed_keys_stay_out_of_the_public_list_and_the_overrides_are_per_locale()
    {
        var admin = await factory.NewSuperAdminAsync();
        var apiKey = NewKey("api");
        var frontKey = NewKey();
        (await admin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "es-419", key = apiKey, value = "Hola <b>{name}</b>", baselineHash = "h" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "es-419", key = frontKey, value = "Hola", baselineHash = "h" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var es = await (await admin.GetAsync("/api/v1/i18n/overrides?locale=es-419")).ReadJsonAsync();
        es.Data().GetProperty("messages").TryGetProperty(apiKey, out _).ShouldBeFalse();
        es.Data().GetProperty("messages").GetProperty(frontKey).GetString().ShouldBe("Hola");

        using var pt = await (await admin.GetAsync("/api/v1/i18n/overrides?locale=pt-BR")).ReadJsonAsync();
        pt.Data().GetProperty("messages").TryGetProperty(frontKey, out _).ShouldBeFalse();

        using var managed = await (await admin.GetAsync("/api/v1/i18n/overrides/managed?locale=es-419")).ReadJsonAsync();
        managed.Data().GetProperty("overrides").EnumerateArray().Select(o => o.GetProperty("key").GetString()).ShouldContain(apiKey);
    }

    [Fact]
    public async Task Writes_are_refused_for_invalid_content_with_stable_codes()
    {
        var admin = await factory.NewSuperAdminAsync();

        async Task<(HttpStatusCode Status, string? Code)> Put(object body)
        {
            var response = await admin.PutAsJsonAsync("/api/v1/i18n/overrides", body);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return (response.StatusCode, null);
            }

            using var json = await response.ReadJsonAsync();
            return (response.StatusCode, json.ErrorBody().GetProperty("code").GetString());
        }

        (await Put(new { locale = "fr-FR", key = "a.b", value = "x", baselineHash = "h" })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await Put(new { locale = "pt-BR", key = "a.b", value = "<a href=\"x\">oi</a>", baselineHash = "h" })).Code.ShouldBe("I18N_HTML_NOT_ALLOWED");
        (await Put(new { locale = "pt-BR", key = "a.b", value = "Olá {name", baselineHash = "h" })).Code.ShouldBe("I18N_INVALID_ICU");
        (await Put(new { locale = "pt-BR", key = "api.a.b", value = "<i>x</i>", baselineHash = "h" })).Code.ShouldBe("I18N_TAG_NOT_SUPPORTED");
        (await Put(new { locale = "pt-BR", key = "a.b", value = "x", baselineHash = "" })).Code.ShouldBe("VALIDATION_ERROR");
        (await Put(new { locale = "pt-BR", key = "a.b", value = new string('x', 2_001), baselineHash = "h" })).Status.ShouldBe(HttpStatusCode.BadRequest);

        (await admin.GetAsync("/api/v1/i18n/overrides?locale=fr-FR")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.GetAsync("/api/v1/i18n/overrides")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Api_baseline_serves_the_flattened_file_catalog_to_the_superadmin()
    {
        var admin = await factory.NewSuperAdminAsync();
        using var pt = await (await admin.GetAsync("/api/v1/i18n/api-baseline?locale=pt-BR")).ReadJsonAsync();
        var messages = pt.Data().GetProperty("messages");
        messages.GetProperty("otp.subject").GetString()!.ShouldContain("Código de verificação");
        using var en = await (await admin.GetAsync("/api/v1/i18n/api-baseline?locale=en-US")).ReadJsonAsync();
        en.Data().GetProperty("messages").GetProperty("otp.subject").GetString().ShouldNotBe(messages.GetProperty("otp.subject").GetString());
    }

    [Fact]
    public async Task Only_the_superadmin_manages_translations()
    {
        var store = await StoreKit.CreateAsync(factory);
        var body = new { locale = "pt-BR", key = NewKey(), value = "x", baselineHash = "h" };

        foreach (var (client, denied) in new[] { (store.Admin, HttpStatusCode.Forbidden), (store.Shopper, HttpStatusCode.Unauthorized) })
        {
            (await client.PutAsJsonAsync("/api/v1/i18n/overrides", body)).StatusCode.ShouldBe(denied);
            (await client.GetAsync("/api/v1/i18n/overrides/managed?locale=pt-BR")).StatusCode.ShouldBe(denied);
            (await client.GetAsync("/api/v1/i18n/api-baseline?locale=pt-BR")).StatusCode.ShouldBe(denied);
            (await client.DeleteAsync($"/api/v1/i18n/overrides/pt-BR/{body.key}")).StatusCode.ShouldBe(denied);
        }

        // O dono da loja lê o público como qualquer visitante.
        (await store.Admin.GetAsync("/api/v1/i18n/overrides?locale=pt-BR")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
