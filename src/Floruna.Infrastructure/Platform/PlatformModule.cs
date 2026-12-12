using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Platform;

/// <summary>
/// Registro dos módulos de plataforma (configuração da loja, assinatura, uso de armazenamento, consultas da
/// plataforma). Fica num arquivo próprio para não disputar o <c>DependencyInjection.cs</c> principal.
/// </summary>
public static class PlatformModule
{
    public static IServiceCollection AddPlatformModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<Domain.Settings.IStoreSettingsRepository, Settings.StoreSettingsRepository>();
        services.AddScoped<Application.Platform.IPlatformQueries, PlatformQueries>();
        services.AddScoped<Domain.Platform.IBillingEventRepository, BillingEventRepository>();
        services.AddScoped<Domain.Platform.IStorageUsageStore, StorageUsageStore>();
        services.AddOptions<Application.Billing.BillingSettings>().BindConfiguration(Application.Billing.BillingSettings.SectionName);
        services.AddHttpClient<Application.Billing.IPlatformSubscriptionGateway, MercadoPagoSubscriptionGateway>((sp, http) =>
                http.BaseAddress = sp.GetRequiredService<IOptions<Payments.MercadoPagoOptions>>().Value.BaseUrl)
            .AddStandardResilienceHandler(resilience =>
            {
                resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
                resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(25);
                resilience.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
                // O POST/PUT do preapproval não tem chave de idempotência: só a consulta (GET) é retentada
                // (retentar a criação poderia gerar uma assinatura duplicada).
                resilience.Retry.MaxRetryAttempts = 2;
                resilience.Retry.DisableForUnsafeHttpMethods();
            });
        services.AddOptions<AiOptions>().BindConfiguration(AiOptions.SectionName);
        services.AddHttpClient<Application.Tenants.IStoreCopyGenerator, AnthropicStoreCopyGenerator>(http => http.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient<Application.Storefront.ICampaignCopyGenerator, Storefront.AnthropicCampaignCopyGenerator>(http => http.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }
}
