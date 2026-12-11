using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Application.Payments;
using Floruna.Domain.Communications;
using Floruna.Domain.Integrations;
using Floruna.Domain.Ordering;
using Floruna.Domain.Payments;
using Floruna.SharedKernel;

namespace Floruna.Application.Integrations;

/// <summary>Entregas de webhook: criação idempotente, reivindicação por lease e a fila de devidas (todas as lojas).</summary>
public interface IWebhookDeliveryRepository
{
    /// <summary>Assinaturas ativas da loja atual que pediram este evento.</summary>
    Task<IReadOnlyList<WebhookSubscription>> ActiveForAsync(string eventType, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(Guid subscriptionId, string eventId, CancellationToken cancellationToken);

    void Add(WebhookDelivery delivery);

    void Add(DeliveryAttempt attempt);

    /// <summary>
    /// Reivindica a entrega (UPDATE condicional: devida, sem lease vivo) e soma uma tentativa. Duas réplicas nunca pegam a
    /// mesma; se a réplica morrer no meio, o lease vence e a entrega volta para a fila.
    /// </summary>
    Task<bool> TryClaimAsync(Guid deliveryId, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken);

    Task<WebhookDelivery?> GetAsync(Guid deliveryId, CancellationToken cancellationToken);

    Task<WebhookSubscription?> GetSubscriptionAsync(Guid subscriptionId, CancellationToken cancellationToken);

    /// <summary>Entregas devidas de TODAS as lojas (job): pendentes ou falhas cujo horário chegou, sem lease vivo.</summary>
    Task<IReadOnlyList<(Guid TenantId, Guid DeliveryId)>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);
}

/// <summary>Resposta do parceiro: o status HTTP (null = nem chegou) e um trecho curto do corpo, para o log.</summary>
public sealed record WebhookSendResult(int? StatusCode, string Snippet)
{
    public bool Ok => StatusCode is >= 200 and < 300;
}

/// <summary>POST assinado ao endpoint do parceiro (adaptador HTTP na Infrastructure).</summary>
public interface IWebhookSender
{
    Task<WebhookSendResult> SendAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <summary>Registra a entrega devida a cada assinatura interessada. Não faz requisição: o job entrega.</summary>
public static class WebhookFanOut
{
    public static async Task EnqueueAsync(
        IWebhookDeliveryRepository deliveries, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock,
        string eventType, object payload, string eventId, CancellationToken cancellationToken)
    {
        // Eventos webhook.* nunca viram webhook: entregar o resultado de uma entrega geraria outra, sem fim.
        if (eventType.StartsWith("webhook.", StringComparison.Ordinal) || tenantContext.Tenant is null)
        {
            return;
        }

        var subscriptions = await deliveries.ActiveForAsync(eventType, cancellationToken);
        if (subscriptions.Count == 0)
        {
            return;
        }

        var json = JsonSerializer.Serialize(payload, WebhookJson.Options);
        var now = clock.GetUtcNow();
        var added = false;
        foreach (var subscription in subscriptions)
        {
            // Idempotente por (assinatura, evento): a outbox pode reentregar o mesmo evento depois de uma falha.
            if (await deliveries.ExistsAsync(subscription.Id, eventId, cancellationToken))
            {
                continue;
            }

            deliveries.Add(WebhookDelivery.Create(tenantContext.RequiredTenantId, subscription.Id, eventType, eventId, json, now));
            added = true;
        }

        if (added)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}

internal static class WebhookJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// Eventos do domínio que viram webhook, com os nomes e o corpo do Nest: pedido criado e mudança de estado levam
/// <c>{orderId, origin, status, paymentStatus, total}</c>; pagamento e reembolso levam os ids.
/// </summary>
internal sealed class WebhookEventHandlers(
    IWebhookDeliveryRepository deliveries, IOrderRepository orders, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : INotificationHandler<DomainEventNotification<OrderPlaced>>,
      INotificationHandler<DomainEventNotification<OrderStatusChanged>>,
      INotificationHandler<DomainEventNotification<PaymentConfirmed>>,
      INotificationHandler<DomainEventNotification<RefundRequested>>,
      INotificationHandler<DomainEventNotification<RefundSucceeded>>
{
    public Task Handle(DomainEventNotification<OrderPlaced> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return OrderAsync("order.created", notification.Event.OrderId, notification.MessageId, cancellationToken);
    }

    public Task Handle(DomainEventNotification<OrderStatusChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return OrderAsync("order.status_changed", notification.Event.OrderId, notification.MessageId, cancellationToken);
    }

    public Task Handle(DomainEventNotification<PaymentConfirmed> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return EnqueueAsync("payment.paid", new { intentId = e.IntentId, orderId = e.OrderId.Value }, notification.MessageId, cancellationToken);
    }

    public Task Handle(DomainEventNotification<RefundRequested> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return EnqueueAsync("refund.requested", new { refundId = e.RefundId, orderId = e.OrderId.Value }, notification.MessageId, cancellationToken);
    }

    public Task Handle(DomainEventNotification<RefundSucceeded> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        return EnqueueAsync("refund.completed", new { refundId = e.RefundId, orderId = e.OrderId.Value }, notification.MessageId, cancellationToken);
    }

    private async Task OrderAsync(string eventType, OrderId orderId, Guid messageId, CancellationToken cancellationToken)
    {
        var order = await orders.GetAsync(orderId, cancellationToken);
        if (order is null)
        {
            return;
        }

        var payload = new
        {
            orderId = order.Id.Value,
            origin = order.Origin,
            status = OrderStatusContract.ToContract(order.Status),
            paymentStatus = order.PaymentStatus,
            total = order.TotalCents,
        };
        await EnqueueAsync(eventType, payload, messageId, cancellationToken);
    }

    private Task EnqueueAsync(string eventType, object payload, Guid messageId, CancellationToken cancellationToken) =>
        WebhookFanOut.EnqueueAsync(deliveries, unitOfWork, tenantContext, clock, eventType, payload, $"{eventType}:{messageId}", cancellationToken);
}

/// <summary>Uma tentativa de entrega (job). Falha do parceiro nunca vira erro: fica registrada e reagendada.</summary>
public sealed record DeliverWebhookCommand(Guid DeliveryId) : ICommand<bool>;

internal sealed class DeliverWebhookHandler(
    IWebhookDeliveryRepository deliveries, IWebhookSender sender, ISecretProtector secrets,
    ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<DeliverWebhookCommand, bool>
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task<Result<bool>> Handle(DeliverWebhookCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        if (!await deliveries.TryClaimAsync(request.DeliveryId, clock.GetUtcNow(), Lease, cancellationToken))
        {
            return false;
        }

        var delivery = await deliveries.GetAsync(request.DeliveryId, cancellationToken);
        if (delivery is null)
        {
            return false;
        }

        var subscription = await deliveries.GetSubscriptionAsync(delivery.SubscriptionId, cancellationToken);
        var started = Stopwatch.GetTimestamp();
        WebhookSendResult result;
        string? refusal = null;
        if (subscription is null || !subscription.Active)
        {
            refusal = "Assinatura removida ou desativada.";
            result = new WebhookSendResult(null, refusal);
        }
        else if (WebhookUrlPolicy.Validate(subscription.Url) is { IsFailure: true } invalid)
        {
            refusal = invalid.Error.Message;
            result = new WebhookSendResult(null, refusal);
        }
        else if (subscription.SecretEncrypted.Length == 0 || secrets.Unprotect(subscription.SecretEncrypted, IntegrationSecretContexts.Webhook(tenantId)) is not { } secret)
        {
            result = new WebhookSendResult(null, "Assinatura sem segredo configurado.");
        }
        else
        {
            var body = JsonSerializer.Serialize(
                new
                {
                    id = delivery.Id,
                    @event = delivery.EventType,
                    occurredAt = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    data = JsonDocument.Parse(delivery.PayloadJson).RootElement,
                },
                WebhookJson.Options);
            var headers = new Dictionary<string, string>
            {
                ["x-flora-signature"] = $"sha256={Sign(secret, body)}",
                ["x-flora-delivery"] = delivery.Id.ToString(),
                ["x-flora-event"] = delivery.EventType,
                ["x-flora-attempt"] = delivery.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            result = await sender.SendAsync(subscription.Url, body, headers, cancellationToken);
        }

        var now = clock.GetUtcNow();
        var durationMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (result.Ok)
        {
            delivery.MarkDelivered(result.StatusCode!.Value, now);
            subscription!.RecordSuccess(now);
        }
        else
        {
            var error = result.StatusCode is { } code ? $"HTTP {code}{(result.Snippet.Length > 0 ? $": {result.Snippet}" : string.Empty)}" : result.Snippet;
            delivery.MarkFailed(error, result.StatusCode, now, giveUp: refusal is not null);
            if (refusal is null)
            {
                subscription?.RecordFailure(error, now);
            }
        }

        deliveries.Add(DeliveryAttempt.Record(
            tenantId, DeliveryTargets.Webhook, delivery.Id, delivery.Attempts, result.Ok ? AttemptOutcomes.Delivered : AttemptOutcomes.Failed,
            result.StatusCode, result.Ok ? result.Snippet : delivery.LastError, durationMs, now));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return result.Ok;
    }

    /// <summary>HMAC-SHA256 do corpo exato enviado, em hex minúsculo (o parceiro recalcula com o segredo <c>whsec_</c>).</summary>
    public static string Sign(string secret, string body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
}
