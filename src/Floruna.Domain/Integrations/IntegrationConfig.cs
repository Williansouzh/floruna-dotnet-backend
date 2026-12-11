using System.Text.RegularExpressions;
using Floruna.SharedKernel;

namespace Floruna.Domain.Integrations;

/// <summary>Eventos que a loja pode assinar (contrato com o front; a mesma lista de <c>INTEGRATION_EVENT_TYPES</c> do Nest).</summary>
public static class IntegrationEventTypes
{
    public static readonly IReadOnlyList<string> All =
    [
        "order.created",
        "order.placed",
        "order.status_changed",
        "order.state-transitioned",
        "catalog.variant.created",
        "catalog.variant.updated",
        "catalog.variant.disabled",
        "catalog.variant.inventory-linked",
        "catalog.category.created",
        "catalog.category.updated",
        "catalog.category.disabled",
        "catalog.category.deleted",
        "catalog.collection.created",
        "catalog.collection.updated",
        "catalog.collection.disabled",
        "catalog.collection.deleted",
        "catalog.collection.membership-changed",
        "inventory.item.created",
        "inventory.item.updated",
        "inventory.item.disabled",
        "composition.created",
        "composition.version.published",
        "composition.archived",
        "payment.intent.created",
        "payment.pending",
        "payment.paid",
        "payment.failed",
        "refund.requested",
        "refund.completed",
        "refund.failed",
        "payment.confirmed-manually",
        "payment.reconciliation-required",
        "inventory.balance.changed",
        "inventory.reconciliation.completed",
        "inventory.discrepancy.detected",
        "inventory.reservation.created",
        "inventory.reservation.committed",
        "inventory.reservation.released",
        "inventory.reservation.expired",
        "inventory.lot.consumed",
        "inventory.allocation.failed",
        "delivery.slot.reserved",
        "delivery.slot.released",
        "delivery.slot.capacity-changed",
        "delivery.blackout.created",
        "delivery.promise.quoted",
        "delivery.promise.accepted",
        "delivery.promise.expired",
        "availability.quote.failed",
        "checkout.started",
        "checkout.completed",
        "checkout.failed",
        "fulfillment.created",
        "fulfillment.scheduled",
        "fulfillment.dispatched",
        "fulfillment.delivered",
        "fulfillment.failed",
        "fulfillment.cancelled",
        "assembly.planned",
        "assembly.allocated",
        "assembly.started",
        "assembly.ready",
        "assembly.blocked",
        "assembly.cancelled",
        "material.consumed",
        "waste.recorded",
        "assembly.yield-calculated",
        "substitution.proposed",
        "substitution.approved",
        "substitution.rejected",
        "substitution.applied",
        "bouquet-preview.sent",
        "bouquet-preview.approved",
        "bouquet-preview.changes-requested",
        "bouquet-preview.expired",
        "bouquet-preview.released",
        "custom-quote.published",
        "custom-quote.accepted",
        "custom-quote.rejected",
        "custom-quote.expired",
        "custom-quote.converted",
        "notification.delivered",
        "notification.failed",
        "webhook.dead-lettered",
        "conversation.started",
        "conversation.handed-off",
        "access.role.updated",
        "access.permission-granted",
        "access.permission-revoked",
        "purchase-order.sent",
        "purchase-order.received",
        "goods.received",
        "inventory.source-of-truth.switched",
    ];

    /// <summary>Assinatura inicial de quem nunca configurou.</summary>
    public static readonly IReadOnlyList<string> Defaults = ["order.created", "order.placed", "order.status_changed"];
}

public static class SubscriptionStates
{
    public const string Healthy = "healthy";
    public const string Failing = "failing";
    public const string Disabled = "disabled";
}

public static class IntegrationErrors
{
    public static readonly Error UrlRequired = Error.Validation("VALIDATION_ERROR", "Informe a URL antes de ativar o webhook.");

    public static Error InvalidUrl(string message) => Error.Validation("VALIDATION_ERROR", message);
}

/// <summary>
/// Endereços que um webhook nunca pode alcançar. A URL é escrita por quem administra a loja, mas quem faz a requisição é
/// o servidor: apontá-la para <c>169.254.169.254</c> ou para um IP interno é pedir que a API leia a rede privada por
/// procuração (SSRF). A checagem é por literal de IP e nome óbvio; DNS que resolve para IP privado depois é risco residual
/// conhecido, mitigado pelo HTTPS obrigatório e pelo timeout curto.
/// </summary>
public static partial class WebhookUrlPolicy
{
    private static readonly HashSet<string> BlockedHosts = new(StringComparer.Ordinal)
    {
        "localhost", "localhost.localdomain", "::1", "[::1]", "metadata.google.internal",
    };

    public static Result Validate(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            return IntegrationErrors.InvalidUrl("URL de webhook inválida.");
        }

        if (url.Scheme != Uri.UriSchemeHttps)
        {
            return IntegrationErrors.InvalidUrl("O webhook deve usar HTTPS.");
        }

        if (url.UserInfo.Length > 0)
        {
            return IntegrationErrors.InvalidUrl("Não use credenciais na URL do webhook.");
        }

        var host = url.Host.ToLowerInvariant();
        return BlockedHosts.Contains(host) || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal)
            || PrivateV4().IsMatch(host) || UniqueLocalV6().IsMatch(host) || LinkLocalV6().IsMatch(host)
            ? IntegrationErrors.InvalidUrl("Endereço privado não é permitido.")
            : Result.Success();
    }

    [GeneratedRegex(@"^(10\.|127\.|0\.|169\.254\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)")]
    private static partial Regex PrivateV4();

    [GeneratedRegex(@"^\[?f[cd]")]
    private static partial Regex UniqueLocalV6();

    [GeneratedRegex(@"^\[?fe[89ab]")]
    private static partial Regex LinkLocalV6();
}

/// <summary>Campos ausentes (null) não mudam.</summary>
public sealed record IntegrationPatch(string? WebhookUrl, bool? WebhookActive, IReadOnlyList<string>? WebhookEvents);

/// <summary>
/// Configuração de webhooks da loja (uma por loja). O segredo de assinatura fica CIFRADO; só a criação ou a rotação o
/// mostra, uma vez.
/// </summary>
public sealed class IntegrationConfig : Entity<Guid>, ITenantOwned
{
    private IntegrationConfig()
        : base(Guid.Empty)
    {
        WebhookUrl = WebhookSecretEncrypted = LastDeliveryError = string.Empty;
        WebhookEvents = [];
    }

    private IntegrationConfig(TenantId tenantId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        WebhookUrl = WebhookSecretEncrypted = LastDeliveryError = string.Empty;
        WebhookEvents = IntegrationEventTypes.Defaults;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string WebhookUrl { get; private set; }

    public string WebhookSecretEncrypted { get; private set; }

    public bool WebhookActive { get; private set; }

    public IReadOnlyList<string> WebhookEvents { get; private set; }

    public DateTimeOffset? LastDeliveryAt { get; private set; }

    public string LastDeliveryError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool HasSecret => WebhookSecretEncrypted.Length > 0;

    public static IntegrationConfig CreateEmpty(TenantId tenantId, DateTimeOffset now) => new(tenantId, now);

    /// <summary>Troca o segredo (já cifrado).</summary>
    public void SetSecret(string encrypted, DateTimeOffset now)
    {
        WebhookSecretEncrypted = encrypted;
        UpdatedAt = now;
    }

    public Result Apply(IntegrationPatch patch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.WebhookUrl is not null)
        {
            var url = patch.WebhookUrl.Trim();
            if (url.Length > 0)
            {
                var check = WebhookUrlPolicy.Validate(url);
                if (check.IsFailure)
                {
                    return check.Error;
                }
            }

            WebhookUrl = url;
        }

        if (patch.WebhookActive is { } active)
        {
            WebhookActive = active;
        }

        if (patch.WebhookEvents is not null)
        {
            WebhookEvents = [.. patch.WebhookEvents.Distinct(StringComparer.Ordinal)];
        }

        UpdatedAt = now;
        return WebhookActive && WebhookUrl.Length == 0 ? IntegrationErrors.UrlRequired : Result.Success();
    }
}

/// <summary>
/// Endpoint que a loja quer avisar: o espelho da configuração como assinatura, com a saúde da entrega. É quem o
/// despachante consulta; o segredo só é decifrado na hora de assinar.
/// </summary>
public sealed class WebhookSubscription : Entity<Guid>, ITenantOwned
{
    public const int MaxError = 300;

    private WebhookSubscription()
        : base(Guid.Empty)
    {
        Url = SecretEncrypted = LastDeliveryError = string.Empty;
        Events = [];
        State = SubscriptionStates.Healthy;
    }

    private WebhookSubscription(TenantId tenantId, string url, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Url = url;
        SecretEncrypted = LastDeliveryError = string.Empty;
        Events = [];
        State = SubscriptionStates.Healthy;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Url { get; private set; }

    public string SecretEncrypted { get; private set; }

    public IReadOnlyList<string> Events { get; private set; }

    public bool Active { get; private set; }

    public string State { get; private set; }

    /// <summary>Falhas seguidas; volta a zero na primeira entrega bem-sucedida.</summary>
    public int ConsecutiveFailures { get; private set; }

    public DateTimeOffset? LastDeliveryAt { get; private set; }

    public string LastDeliveryError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Falhas seguidas até o endpoint aparecer como <c>failing</c> na tela de integrações.</summary>
    public const int FailingAfter = 3;

    public static WebhookSubscription Create(TenantId tenantId, string url, DateTimeOffset now) => new(tenantId, url, now);

    public void RecordSuccess(DateTimeOffset now)
    {
        LastDeliveryAt = now;
        LastDeliveryError = string.Empty;
        ConsecutiveFailures = 0;
        State = SubscriptionStates.Healthy;
        UpdatedAt = now;
    }

    /// <summary>Marca <c>failing</c> depois de <see cref="FailingAfter"/> falhas seguidas, sem desativar por conta própria.</summary>
    public void RecordFailure(string error, DateTimeOffset now)
    {
        LastDeliveryError = error.Length > MaxError ? error[..MaxError] : error;
        ConsecutiveFailures++;
        if (Active && ConsecutiveFailures >= FailingAfter)
        {
            State = SubscriptionStates.Failing;
        }

        UpdatedAt = now;
    }

    /// <summary>Espelha a configuração. Desativar marca <c>disabled</c>; reativar volta a <c>healthy</c> (o Nest só voltava na primeira entrega).</summary>
    public void Mirror(IReadOnlyList<string> events, bool active, string? secretEncrypted, DateTimeOffset now)
    {
        Events = events;
        if (!string.IsNullOrEmpty(secretEncrypted))
        {
            SecretEncrypted = secretEncrypted;
        }

        if (!active)
        {
            State = SubscriptionStates.Disabled;
        }
        else if (!Active && State == SubscriptionStates.Disabled)
        {
            State = SubscriptionStates.Healthy;
        }

        Active = active;
        UpdatedAt = now;
    }
}
