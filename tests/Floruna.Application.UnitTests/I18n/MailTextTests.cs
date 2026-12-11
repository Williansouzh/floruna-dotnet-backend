using Floruna.Application.Abstractions;
using Floruna.Application.I18n;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using NSubstitute;

namespace Floruna.Application.UnitTests.I18n;

public sealed class MailTextTests
{
    private static readonly TenantId Tenant = TenantId.New();

    private static MailTextFactory Factory(
        Dictionary<string, string>? overridesEn = null, Dictionary<string, string>? overridesPt = null, string tenantLocale = "pt-BR")
    {
        var translations = Substitute.For<ITranslationStore>();
        translations.MessagesAsync("en-US", Arg.Any<CancellationToken>()).Returns(overridesEn ?? []);
        translations.MessagesAsync("pt-BR", Arg.Any<CancellationToken>()).Returns(overridesPt ?? []);
        translations.MessagesAsync("es-419", Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        var catalog = Substitute.For<IApiMessageCatalog>();
        catalog.Baseline("pt-BR").Returns(new Dictionary<string, string> { ["greet"] = "Olá, {name}", ["only.pt"] = "Só em português" });
        catalog.Baseline("en-US").Returns(new Dictionary<string, string> { ["greet"] = "Hello, {name}" });
        catalog.Baseline("es-419").Returns(new Dictionary<string, string>());
        var context = new TenantContext();
        context.Set(new ResolvedTenant(Tenant, "flora", TenantStatus.Active, TenantPlan.Pro));
        var tenants = Substitute.For<ITenantRepository>();
        var tenant = Floruna.Domain.Platform.Tenant.Create("Flora & Cia", "flora", DateTimeOffset.UnixEpoch).Value;
        tenants.GetByIdAsync(Tenant, Arg.Any<CancellationToken>()).Returns(tenant);
        _ = tenantLocale;
        return new MailTextFactory(translations, catalog, context, tenants);
    }

    [Fact]
    public async Task The_published_override_wins_over_the_file_and_the_file_over_the_default_language()
    {
        var text = await Factory(overridesEn: new() { ["api.greet"] = "Dear {name}" }).CreateAsync("en-US", default);
        text.T("greet", ("name", "Ana")).ShouldBe("Dear Ana");
        text.T("only.pt").ShouldBe("Só em português"); // falta em en-US: cai no idioma padrão

        var file = await Factory().CreateAsync("en-US", default);
        file.T("greet", ("name", "Ana")).ShouldBe("Hello, Ana");
    }

    [Fact]
    public async Task Overrides_of_the_front_catalog_without_the_api_prefix_are_ignored_and_unknown_keys_come_back_as_the_key()
    {
        var text = await Factory(overridesPt: new() { ["greet"] = "NÃO DEVE APARECER" }).CreateAsync(null, default);
        text.T("greet", ("name", "Ana")).ShouldBe("Olá, Ana");
        text.T("nao.existe").ShouldBe("nao.existe");
    }

    [Fact]
    public async Task An_unsupported_recipient_language_falls_back_to_the_store_and_the_store_name_and_money_come_from_the_store()
    {
        var text = await Factory().CreateAsync("fr-FR", default);
        text.Locale.ShouldBe("pt-BR");
        text.StoreName.ShouldBe("Flora & Cia");
        text.Money(12_345).ShouldContain("R$");
    }
}
