using System.Collections.Concurrent;
using Floruna.Application.Billing;
using Floruna.SharedKernel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>Gateway de assinaturas da plataforma em memória: guarda o estado de cada assinatura e permite simular falhas.</summary>
public sealed class FakePlatformSubscriptionGateway : IPlatformSubscriptionGateway
{
    public ConcurrentDictionary<string, (string Status, long AmountCents, string ExternalReference)> Subscriptions { get; } = new();

    public bool FailUpdates { get; set; }

    public bool FailCancels { get; set; }

    public int Created { get; private set; }

    public string? LastToken { get; private set; }

    public void SetStatus(string id, string status) => Subscriptions[id] = Subscriptions[id] with { Status = status };

    public Task<Result<SubscriptionCheckout>> CreateAsync(string accessToken, SubscriptionRequest request, CancellationToken cancellationToken)
    {
        LastToken = accessToken;
        var id = $"pre-{Guid.NewGuid():N}";
        Created++;
        Subscriptions[id] = ("pending", request.AmountCents, request.ExternalReference);
        return Task.FromResult<Result<SubscriptionCheckout>>(new SubscriptionCheckout(id, $"https://mp.test/checkout/{id}"));
    }

    public Task<Result> UpdateAsync(string accessToken, string subscriptionId, string reason, long amountCents, CancellationToken cancellationToken)
    {
        if (FailUpdates)
        {
            return Task.FromResult(Result.Failure(Error.Validation("VALIDATION_ERROR", "Cartão recusado.")));
        }

        Subscriptions[subscriptionId] = Subscriptions[subscriptionId] with { AmountCents = amountCents };
        return Task.FromResult(Result.Success());
    }

    public Task<Result> CancelAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken)
    {
        if (FailCancels)
        {
            return Task.FromResult(Result.Failure(Error.Validation("VALIDATION_ERROR", "Não foi possível cancelar agora. Tente novamente.")));
        }

        if (Subscriptions.ContainsKey(subscriptionId))
        {
            SetStatus(subscriptionId, "cancelled");
        }

        return Task.FromResult(Result.Success());
    }

    public Task<Result<SubscriptionInfo>> GetAsync(string accessToken, string subscriptionId, CancellationToken cancellationToken) =>
        Task.FromResult<Result<SubscriptionInfo>>(Subscriptions.TryGetValue(subscriptionId, out var s)
            ? new SubscriptionInfo(subscriptionId, s.Status, s.ExternalReference)
            : Error.Upstream("GATEWAY_UNAVAILABLE", "não encontrada"));
}

public static class BillingFactoryExtensions
{
    /// <summary>API com assinaturas HABILITADAS (token da plataforma presente) e o gateway de mentira.</summary>
    public static WebApplicationFactory<Program> WithBilling(this FlorunaApiFactory factory, FakePlatformSubscriptionGateway gateway) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Billing:PlatformAccessToken"] = "platform-token-de-teste",
                ["Billing:FrontendUrl"] = "https://painel.floruna.test",
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<IPlatformSubscriptionGateway>(gateway));
        });
}
