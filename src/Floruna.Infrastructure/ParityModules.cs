using Floruna.Domain.Identity;
using Floruna.Domain.Inventory;
using Floruna.Infrastructure.Inventory;
using Floruna.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Infrastructure;

/// <summary>
/// Registro dos módulos portados na rodada de paridade com o Nest (permissões, conferência de estoque,
/// privacidade, operação). Fica à parte de <c>DependencyInjection.cs</c> para não colidir com outras frentes.
/// </summary>
internal static class ParityModules
{
    public static IServiceCollection AddParityModules(this IServiceCollection services)
    {
        services.AddScoped<IPermissionGrantRepository, PermissionGrantRepository>();
        services.AddScoped<IStockReconciliationRepository, StockReconciliationRepository>();
        services.AddScoped<Domain.Compositions.ICompositionRepository, Compositions.CompositionRepository>();
        services.AddScoped<Application.Compositions.ICompositionQueries, Compositions.CompositionQueries>();
        services.AddScoped<Domain.Production.IProductionRepository, Production.ProductionRepository>();
        services.AddScoped<Application.Production.IProductionQueries, Production.ProductionQueries>();
        services.AddScoped<IInventoryItemRepository, InventoryItemRepository>();
        services.AddScoped<Application.Inventory.IInventorySourceQueries, InventorySourceQueries>();
        services.AddScoped<Application.Availability.IAvailabilityStore, Availability.AvailabilityStore>();
        services.AddSingleton<Application.Operations.OperationalMetrics>();
        services.AddSingleton<Operations.AppLogSink>();
        services.AddSingleton<Application.Operations.IAppLogSink>(sp => sp.GetRequiredService<Operations.AppLogSink>());
        services.AddHostedService(sp => sp.GetRequiredService<Operations.AppLogSink>());
        services.AddScoped<Application.Operations.IAppLogQueries, Operations.AppLogQueries>();
        services.AddScoped<Domain.Fulfillments.IFulfillmentRepository, Fulfillments.FulfillmentRepository>();
        services.AddScoped<Application.Communications.IDeliveryLogQueries, Communications.DeliveryLogQueries>();
        services.AddScoped<Application.Communications.INotificationTemplateRepository, Communications.NotificationTemplateRepository>();
        services.AddScoped<Application.I18n.ITranslationStore, I18n.TranslationStore>();
        services.AddSingleton<Application.I18n.IApiMessageCatalog, I18n.ApiMessageCatalog>();
        services.AddScoped<Application.Privacy.IPrivacyStore, Privacy.PrivacyStore>();
        services.AddScoped<Application.Whatsapp.IWhatsappRepository, Whatsapp.WhatsappRepository>();
        services.AddScoped<Application.Integrations.IIntegrationRepository, Integrations.IntegrationRepository>();
        services.AddScoped<Application.Fiscal.IFiscalRepository, Fiscal.FiscalRepository>();
        services.AddScoped<Domain.Shipping.IShippingSettingsRepository, Shipping.ShippingSettingsRepository>();
        services.AddScoped<Domain.Shipping.IShippingConnectionRepository, Shipping.ShippingConnectionRepository>();
        services.AddScoped<Domain.Shipping.IShippingLabelRepository, Shipping.ShippingLabelRepository>();
        services.AddSingleton<Application.Shipping.IShippingRateCache, Shipping.ShippingRateCache>();
        services.AddOptions<Application.Shipping.MelhorEnvioSettings>().BindConfiguration(Application.Shipping.MelhorEnvioSettings.SectionName);
        // Teto largo: pagar/gerar etiqueta pode levar dezenas de segundos (no sandbox, minutos). A cotação, que roda dentro do checkout,
        // tem o próprio prazo curto no cliente (QuoteTimeout); passou dele, entra a contingência da loja.
        services.AddHttpClient<Application.Shipping.IMelhorEnvioClient, Shipping.MelhorEnvioClient>(http => http.Timeout = TimeSpan.FromSeconds(90));
        services.AddOptions<Fiscal.FiscalProviderOptions>().BindConfiguration(Fiscal.FiscalProviderOptions.SectionName);
        services.AddHttpClient<Fiscal.HttpFiscalProvider>(http => http.Timeout = TimeSpan.FromSeconds(20));
        // Teto largo: com a SEFAZ lenta o provedor segura a resposta por dezenas de segundos. Só a fila chama, nunca a venda.
        services.AddHttpClient<Fiscal.NotasDevFiscalProvider>(http => http.Timeout = TimeSpan.FromSeconds(90));
        services.AddSingleton<Fiscal.FiscalEmitterCache>();
        services.AddHostedService<Fiscal.FiscalCreditsJob>();
        services.AddTransient<Application.Fiscal.IFiscalProvider>(sp =>
            string.Equals(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Fiscal.FiscalProviderOptions>>().Value.Provider, Fiscal.NotasDevFiscalProvider.Name, StringComparison.OrdinalIgnoreCase)
                ? sp.GetRequiredService<Fiscal.NotasDevFiscalProvider>()
                : sp.GetRequiredService<Fiscal.HttpFiscalProvider>());
        services.AddScoped<Application.Integrations.IWebhookDeliveryStore, Integrations.WebhookDeliveryStore>();
        services.AddHttpClient<Application.Integrations.IWebhookTransport, Integrations.HttpWebhookTransport>(http => http.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectCallback = Integrations.HttpWebhookTransport.ConnectToPublicAddressAsync,
            });
        services.AddSingleton<Integrations.WebhookDispatchJob>();
        services.AddHostedService(sp => sp.GetRequiredService<Integrations.WebhookDispatchJob>());
        return services;
    }
}
