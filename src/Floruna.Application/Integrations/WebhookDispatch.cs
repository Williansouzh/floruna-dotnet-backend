using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Application.Payments;
using Floruna.Domain.Communications;
using Floruna.Domain.Compositions;
using Floruna.Domain.CustomOrders;
using Floruna.Domain.Integrations;
using Floruna.Domain.Ordering;
using Floruna.Domain.Payments;
using Floruna.Domain.Substitutions;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Floruna.Application.Integrations;

/// <summary>Resposta do parceiro (o corpo já vem lido como texto).</summary>
public sealed record WebhookTransportResponse(int StatusCode, string Body);

/// <summary>HTTP de saída dos webhooks. Falha de rede ou tempo esgotado sobem como exceção (viram tentativa falha).</summary>
public interface IWebhookTransport
{
    Task<WebhookTransportResponse> PostAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <summary>Persistência do despachante. As operações de entrega rodam sempre no contexto de UMA loja, menos <see cref="DueAsync"/> (job).</summary>
public interface IWebhookDeliveryStore
{
    /// <summary>Assinaturas ativas (no máximo 20), sem rastreamento.</summary>
    Task<IReadOnlyList<WebhookSubscription>> ActiveSubscriptionsAsync(CancellationToken cancellationToken);

    /// <summary>Assinatura rastreada (null se foi removida).</summary>
    Task<WebhookSubscription?> GetSubscriptionAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> DeliveryExistsAsync(Guid subscriptionId, string eventId, CancellationToken cancellationToken);

    void Add(WebhookDelivery delivery);

    void Add(DeliveryAttempt attempt);

    /// <summary>
    /// Reivindica a entrega com UPDATE condicional (pendente ou falha, vencida, sem lease ativo): conta a tentativa e prende o
    /// lease. Devolve a entrega rastreada, ou null se outra réplica chegou antes ou ainda não venceu.
    /// </summary>
    Task<WebhookDelivery?> ClaimAsync(Guid id, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Consulta de PLATAFORMA (job): entregas vencidas de todas as lojas, a mais antiga primeiro.</summary>
    Task<IReadOnlyList<(TenantId TenantId, Guid DeliveryId)>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);
}

/// <summary>Entrega de webhooks: registra a entrega devida a cada assinatura interessada e tenta, com tentativa persistida e fila de mortas.</summary>
public interface IWebhookDispatcher
{
    /// <summary>Registra (idempotente por assinatura + evento) e tenta na hora. Nunca propaga falha de parceiro.</summary>
    Task EnqueueAsync(string eventType, JsonObject data, string eventId, CancellationToken cancellationToken);

    /// <summary>Uma tentativa. Falhar aqui nunca propaga para quem gerou o evento.</summary>
    Task AttemptAsync(Guid deliveryId, CancellationToken cancellationToken);
}

public static partial class WebhookSigning
{
    public const string UserAgent = "FloraLis-Webhooks/1.0";
    public const int ResponseSnippet = 200;

    /// <summary><c>sha256=</c> + HMAC-SHA256 hexadecimal minúsculo do corpo, com o segredo da assinatura (mesmo formato do Nest).</summary>
    public static string Sign(string secret, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
        return "sha256=" + Convert.ToHexStringLower(mac);
    }

    public static string Snippet(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : Trim(Whitespace().Replace(text, " ").Trim(), ResponseSnippet);

    /// <summary>Erro que vai para o log e para a tela: sem token nem segredo.</summary>
    public static string Safe(string message) =>
        Trim(Secret().Replace(Bearer().Replace(message, "Bearer [redacted]"), "[secret]"), WebhookDelivery.MaxError);

    private static string Trim(string value, int max) => value.Length > max ? value[..max] : value;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"whsec_[A-Za-z0-9_-]+")]
    private static partial Regex Secret();
}

internal sealed class WebhookDispatcher(
    IWebhookDeliveryStore store, ISecretProtector secrets, ITenantContext tenantContext, IUnitOfWork unitOfWork, IWebhookTransport transport, TimeProvider clock,
    ILogger<WebhookDispatcher> logger) : IWebhookDispatcher
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task EnqueueAsync(string eventType, JsonObject data, string eventId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        // Eventos webhook.* não são propagados: entregar o resultado de uma entrega geraria outra, sem fim.
        if (eventType.StartsWith("webhook.", StringComparison.Ordinal))
        {
            return;
        }

        var tenantId = tenantContext.RequiredTenantId;
        var created = new List<Guid>();
        foreach (var subscription in await store.ActiveSubscriptionsAsync(cancellationToken))
        {
            if (!subscription.Events.Contains(eventType) || await store.DeliveryExistsAsync(subscription.Id, eventId, cancellationToken))
            {
                continue;
            }

            var delivery = WebhookDelivery.Create(tenantId, subscription.Id, eventType, eventId, data.ToJsonString(), clock.GetUtcNow());
            store.Add(delivery);
            created.Add(delivery.Id);
        }

        if (created.Count == 0)
        {
            return;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        foreach (var id in created)
        {
            await AttemptAsync(id, cancellationToken);
        }
    }

    public async Task AttemptAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        try
        {
            await AttemptCoreAsync(deliveryId, cancellationToken);
        }
#pragma warning disable CA1031 // falha de entrega nunca derruba quem gerou o evento: fica no log e a próxima rodada tenta de novo
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Webhook {DeliveryId}: falha inesperada ao entregar.", deliveryId);
        }
    }

    private async Task AttemptCoreAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var delivery = await store.ClaimAsync(deliveryId, now, Lease, cancellationToken);
        if (delivery is null)
        {
            return;
        }

        var subscription = await store.GetSubscriptionAsync(delivery.SubscriptionId, cancellationToken);
        if (subscription is not { Active: true })
        {
            delivery.MarkDead("Assinatura removida ou desativada.", now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return;
        }

        var started = clock.GetTimestamp();
        var (statusCode, snippet, error) = await SendAsync(subscription, delivery, cancellationToken);
        var duration = (int)Math.Min(int.MaxValue, clock.GetElapsedTime(started).TotalMilliseconds);
        var finished = clock.GetUtcNow();
        var tenantId = tenantContext.RequiredTenantId;

        if (error is null)
        {
            store.Add(DeliveryAttempt.Record(tenantId, DeliveryTargets.Webhook, delivery.Id, delivery.Attempts, AttemptOutcomes.Delivered, statusCode, snippet, duration, finished));
            delivery.MarkDelivered(statusCode!.Value, finished);
            subscription.RecordSuccess(finished);
        }
        else
        {
            store.Add(DeliveryAttempt.Record(tenantId, DeliveryTargets.Webhook, delivery.Id, delivery.Attempts, AttemptOutcomes.Failed, statusCode, error, duration, finished));
            var dead = delivery.MarkFailed(error, statusCode, finished);
            subscription.RecordFailure(error, finished);
            if (dead)
            {
                logger.LogError("Webhook {Event} para {Url} desistiu após {Attempts} tentativas: {Error}", delivery.EventType, subscription.Url, delivery.Attempts, error);
            }
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Monta, assina e envia. Devolve o status, um trecho da resposta e o erro (null = entregue).</summary>
    private async Task<(int? Status, string Snippet, string? Error)> SendAsync(WebhookSubscription subscription, WebhookDelivery delivery, CancellationToken cancellationToken)
    {
        // A política é revalidada a cada entrega: a assinatura pode ter sido gravada antes de uma regra mais dura.
        var policy = WebhookUrlPolicy.Validate(subscription.Url);
        if (policy.IsFailure)
        {
            return (null, string.Empty, WebhookSigning.Safe(policy.Error.Message));
        }

        if (subscription.SecretEncrypted.Length == 0)
        {
            return (null, string.Empty, "Assinatura sem segredo configurado.");
        }

        var secret = secrets.Unprotect(subscription.SecretEncrypted, IntegrationSecretContexts.Webhook(tenantContext.RequiredTenantId));
        if (secret is null)
        {
            return (null, string.Empty, "Segredo do webhook ilegível.");
        }

        var body = new JsonObject
        {
            ["id"] = delivery.Id.ToString(),
            ["event"] = delivery.EventType,
            ["occurredAt"] = CatalogMapping.Iso(clock.GetUtcNow()),
            ["data"] = JsonNode.Parse(delivery.PayloadJson),
        }.ToJsonString();
        var headers = new Dictionary<string, string>
        {
            ["user-agent"] = WebhookSigning.UserAgent,
            ["x-flora-signature"] = WebhookSigning.Sign(secret, body),
            ["x-flora-delivery"] = delivery.Id.ToString(),
            ["x-flora-event"] = delivery.EventType,
            ["x-flora-attempt"] = delivery.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        try
        {
            var response = await transport.PostAsync(new Uri(subscription.Url), body, headers, cancellationToken);
            var snippet = WebhookSigning.Snippet(response.Body);
            return response.StatusCode is >= 200 and < 300
                ? (response.StatusCode, snippet, null)
                : (response.StatusCode, snippet, WebhookSigning.Safe($"HTTP {response.StatusCode}{(snippet.Length > 0 ? ": " + snippet : string.Empty)}"));
        }
#pragma warning disable CA1031 // qualquer falha do transporte (rede, tempo esgotado, TLS) é uma tentativa falha
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return (null, string.Empty, WebhookSigning.Safe(string.IsNullOrWhiteSpace(ex.Message) ? "Falha de entrega." : ex.Message));
        }
    }
}

/// <summary>
/// Traduz os eventos de domínio do .NET para os eventos de integração do contrato (os mesmos nomes do Nest) e os entrega aos
/// webhooks da loja. Roda como handler da outbox: o recibo por handler evita entrega dupla no retry.
/// </summary>
internal sealed class WebhookEventHandlers(IWebhookDispatcher dispatcher, IOrderRepository orders)
    : INotificationHandler<DomainEventNotification<OrderPlaced>>,
      INotificationHandler<DomainEventNotification<OrderStatusChanged>>,
      INotificationHandler<DomainEventNotification<PaymentConfirmed>>,
      INotificationHandler<DomainEventNotification<RefundRequested>>,
      INotificationHandler<DomainEventNotification<RefundSucceeded>>,
      INotificationHandler<DomainEventNotification<CustomQuoteChanged>>,
      INotificationHandler<DomainEventNotification<CompositionCreated>>,
      INotificationHandler<DomainEventNotification<CompositionArchived>>,
      INotificationHandler<DomainEventNotification<BouquetPreviewChanged>>,
      INotificationHandler<DomainEventNotification<SubstitutionChanged>>,
      INotificationHandler<DomainEventNotification<IntegrationEvent>>,
      INotificationHandler<DomainEventNotification<Domain.Fulfillments.FulfillmentEvent>>,
      INotificationHandler<DomainEventNotification<Domain.Production.AssemblyJobChanged>>,
      INotificationHandler<DomainEventNotification<Domain.Availability.AvailabilityQuoteFailed>>
{
    public async Task Handle(DomainEventNotification<OrderPlaced> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        var order = await orders.GetAsync(e.OrderId, cancellationToken);
        if (order is null)
        {
            return;
        }

        var snapshot = OrderSnapshot(order);
        await Send("order.created", snapshot, notification, cancellationToken);
        await Send("order.placed", OrderSnapshot(order), notification, cancellationToken);
    }

    public async Task Handle(DomainEventNotification<OrderStatusChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        var order = await orders.GetAsync(e.OrderId, cancellationToken);
        if (order is not null)
        {
            await Send("order.status_changed", OrderSnapshot(order), notification, cancellationToken);
        }

        await Send(
            "order.state-transitioned",
            new JsonObject
            {
                ["eventVersion"] = 1,
                ["orderId"] = e.OrderId.Value.ToString(),
                ["fromState"] = OrderStatusContract.ToContract(e.From),
                ["toState"] = OrderStatusContract.ToContract(e.To),
            },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<PaymentConfirmed> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            "payment.paid",
            new JsonObject { ["intentId"] = e.IntentId.ToString(), ["orderId"] = e.OrderId.Value.ToString(), ["outcome"] = "paid", ["currency"] = "BRL" },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<RefundRequested> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send("refund.requested", new JsonObject { ["refundId"] = e.RefundId.ToString(), ["orderId"] = e.OrderId.Value.ToString() }, notification, cancellationToken);
    }

    public Task Handle(DomainEventNotification<RefundSucceeded> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            "refund.completed",
            new JsonObject { ["refundId"] = e.RefundId.ToString(), ["orderId"] = e.OrderId.Value.ToString(), ["scope"] = e.Scope.ToString().ToLowerInvariant() },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<CustomQuoteChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        // Rascunho não é evento do contrato.
        return e.State == QuoteState.Draft
            ? Task.CompletedTask
            : Send(
                "custom-quote." + e.State.ToString().ToLowerInvariant(),
                new JsonObject { ["quoteId"] = e.QuoteId.ToString(), ["requestId"] = e.RequestId.ToString(), ["state"] = e.State.ToString().ToLowerInvariant() },
                notification,
                cancellationToken);
    }

    public Task Handle(DomainEventNotification<CompositionCreated> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            "composition.created",
            new JsonObject { ["compositionId"] = e.CompositionId.ToString(), ["variantId"] = e.VariantId, ["draftVersionId"] = e.DraftVersionId.ToString() },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<CompositionArchived> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send("composition.archived", new JsonObject { ["compositionId"] = e.CompositionId.ToString(), ["variantId"] = e.VariantId }, notification, cancellationToken);
    }

    public Task Handle(DomainEventNotification<BouquetPreviewChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            "bouquet-preview." + e.Kind.Replace('_', '-'),
            new JsonObject { ["orderId"] = e.OrderId.Value.ToString(), ["previewId"] = e.PreviewId.ToString(), ["kind"] = e.Kind },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<SubstitutionChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        // Só os quatro do contrato (expiração da proposta não tem evento próprio no Nest).
        var name = e.State switch
        {
            ProposalState.Proposed => "proposed",
            ProposalState.Approved => "approved",
            ProposalState.Rejected => "rejected",
            ProposalState.Applied => "applied",
            _ => null,
        };
        return name is null
            ? Task.CompletedTask
            : Send(
                "substitution." + name,
                new JsonObject { ["proposalId"] = e.ProposalId.ToString(), ["orderId"] = e.OrderId.Value.ToString(), ["state"] = e.State.ToString().ToLowerInvariant() },
                notification,
                cancellationToken);
    }

    /// <summary>Catálogo e estoque: o agregado já montou o corpo no formato do contrato.</summary>
    public Task Handle(DomainEventNotification<IntegrationEvent> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var data = JsonSerializer.SerializeToNode(notification.Event.Data) as JsonObject ?? [];
        return Send(notification.Event.Type, data, notification, cancellationToken);
    }

    public Task Handle(DomainEventNotification<Domain.Fulfillments.FulfillmentEvent> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            e.Type,
            new JsonObject
            {
                ["fulfillmentId"] = e.FulfillmentId.ToString(),
                ["orderId"] = e.OrderId.ToString(),
                ["method"] = e.Method,
                ["state"] = e.State,
                ["version"] = e.Version,
                ["scheduledFor"] = IsoOrNull(e.ScheduledFor),
                ["dispatchedAt"] = IsoOrNull(e.DispatchedAt),
                ["deliveredAt"] = IsoOrNull(e.DeliveredAt),
                ["lineCount"] = e.LineCount,
            },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<Domain.Production.AssemblyJobChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return Send(
            e.Type,
            new JsonObject
            {
                ["jobId"] = e.JobId.ToString(),
                ["orderId"] = e.OrderId.ToString(),
                ["orderItemIndex"] = e.OrderItemIndex,
                ["state"] = e.State,
                ["version"] = e.Version,
                ["quantity"] = e.Quantity,
                ["dueDate"] = e.DueDate,
                ["compositionVersionId"] = e.CompositionVersionId == Guid.Empty ? null : e.CompositionVersionId.ToString(),
                ["lineCount"] = e.LineCount,
            },
            notification,
            cancellationToken);
    }

    public Task Handle(DomainEventNotification<Domain.Availability.AvailabilityQuoteFailed> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        var data = new JsonObject
        {
            ["quoteId"] = e.QuoteId.ToString(),
            ["variantId"] = e.VariantId,
            ["quantity"] = e.Quantity,
            ["targetDate"] = e.TargetDate,
            ["compositionVersionId"] = e.CompositionVersionId?.ToString(),
            ["maxQuantity"] = e.MaxQuantity,
            ["reasons"] = JsonSerializer.SerializeToNode(e.Reasons),
            ["shortages"] = JsonSerializer.SerializeToNode(e.Shortages, WebJson),
        };
        return Send("availability.quote.failed", data, notification, cancellationToken);
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string? IsoOrNull(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;

    private static JsonObject OrderSnapshot(Order order) => new()
    {
        ["orderId"] = order.Id.Value.ToString(),
        ["origin"] = order.Origin,
        ["status"] = OrderStatusContract.ToContract(order.Status),
        ["paymentStatus"] = order.PaymentStatus,
        ["total"] = order.TotalCents,
    };

    private Task Send<T>(string eventType, JsonObject data, DomainEventNotification<T> notification, CancellationToken cancellationToken)
        where T : IDomainEvent =>
        dispatcher.EnqueueAsync(eventType, data, $"{eventType}:{notification.MessageId}", cancellationToken);
}
