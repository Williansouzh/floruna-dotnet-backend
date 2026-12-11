using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Domain.Integrations;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Integrations;

/// <summary>Configuração de webhooks (contrato do Nest). O segredo só aparece em <c>secret</c>, na resposta que o criou ou rodou.</summary>
public sealed record IntegrationView(
    string WebhookUrl, bool WebhookActive, IReadOnlyList<string> WebhookEvents, bool HasSecret, string? LastDeliveryAt, string LastDeliveryError, string EndpointState)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Secret { get; init; }

    internal static IntegrationView Of(IntegrationConfig? config, WebhookSubscription? health, string? secret = null)
    {
        var lastAt = health?.LastDeliveryAt ?? config?.LastDeliveryAt;
        return new(
            config?.WebhookUrl ?? string.Empty,
            config?.WebhookActive ?? false,
            config?.WebhookEvents ?? IntegrationEventTypes.Defaults,
            config?.HasSecret ?? false,
            lastAt is { } at ? CatalogMapping.Iso(at) : null,
            health?.LastDeliveryError ?? config?.LastDeliveryError ?? string.Empty,
            health?.State ?? SubscriptionStates.Healthy)
        {
            Secret = secret,
        };
    }
}

public interface IIntegrationRepository
{
    Task<IntegrationConfig?> GetAsync(CancellationToken cancellationToken);

    void Add(IntegrationConfig config);

    /// <summary>Assinatura da URL, rastreada (null se não existe).</summary>
    Task<WebhookSubscription?> FindSubscriptionAsync(string url, CancellationToken cancellationToken);

    void Add(WebhookSubscription subscription);
}

public static class IntegrationSecretContexts
{
    public static string Webhook(TenantId tenantId) => $"integration-webhook:{tenantId}";
}

public sealed record GetIntegrationQuery : IQuery<IntegrationView>;

public sealed record UpdateIntegrationCommand(string? WebhookUrl, bool? WebhookActive, IReadOnlyList<string>? WebhookEvents, bool? RotateSecret) : ICommand<IntegrationView>;

internal sealed class UpdateIntegrationValidator : AbstractValidator<UpdateIntegrationCommand>
{
    public UpdateIntegrationValidator()
    {
        RuleFor(x => x.WebhookUrl)
            .Must(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "ftp" && uri.Host.Length > 0)
            .WithMessage("webhookUrl deve ser uma URL com protocolo.")
            .When(x => x.WebhookUrl is not null);
        RuleForEach(x => x.WebhookEvents).Must(e => IntegrationEventTypes.All.Contains(e)).WithMessage("webhookEvents contém um evento desconhecido.");
    }
}

internal sealed class IntegrationHandlers(IIntegrationRepository repository, ISecretProtector secrets, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetIntegrationQuery, IntegrationView>,
      ICommandHandler<UpdateIntegrationCommand, IntegrationView>
{
    public async Task<Result<IntegrationView>> Handle(GetIntegrationQuery request, CancellationToken cancellationToken)
    {
        var config = await repository.GetAsync(cancellationToken);
        var health = config is { WebhookUrl.Length: > 0 } ? await repository.FindSubscriptionAsync(config.WebhookUrl, cancellationToken) : null;
        return IntegrationView.Of(config, health);
    }

    public async Task<Result<IntegrationView>> Handle(UpdateIntegrationCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        var existing = await repository.GetAsync(cancellationToken);
        var config = existing ?? IntegrationConfig.CreateEmpty(tenantId, now);

        // O segredo nasce na primeira configuração e só roda quando pedido; aparece UMA vez, na resposta.
        string? secret = null;
        if (request.RotateSecret == true || !config.HasSecret)
        {
            secret = $"whsec_{Base64Url(RandomNumberGenerator.GetBytes(24))}";
            config.SetSecret(secrets.Protect(secret, IntegrationSecretContexts.Webhook(tenantId)), now);
        }

        var applied = config.Apply(new IntegrationPatch(request.WebhookUrl, request.WebhookActive, request.WebhookEvents), now);
        if (applied.IsFailure)
        {
            return applied.Error;
        }

        if (existing is null)
        {
            repository.Add(config);
        }

        // Espelha como assinatura: é ela que o despachante entrega (com tentativa persistida), não a configuração.
        WebhookSubscription? subscription = null;
        if (config.WebhookUrl.Length > 0)
        {
            subscription = await repository.FindSubscriptionAsync(config.WebhookUrl, cancellationToken);
            if (subscription is null)
            {
                subscription = WebhookSubscription.Create(tenantId, config.WebhookUrl, now);
                repository.Add(subscription);
            }

            subscription.Mirror(config.WebhookEvents, config.WebhookActive, config.WebhookSecretEncrypted, now);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return IntegrationView.Of(config, subscription, secret);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
