using System.Text.Json;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Communications;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Communications;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record NotificationResponse(
    string Id, string EventType, string AggregateType, string AggregateId, string Channel, string TemplateKey, int TemplateVersion, string Subject,
    string RecipientMasked, string State, int Attempts, string NextAttemptAt, string? LeaseUntil, string? DeliveredAt, string LastError, JsonElement Context,
    string IdempotencyKey, string CreatedAt, string UpdatedAt)
{
    public static NotificationResponse From(Notification n)
    {
        ArgumentNullException.ThrowIfNull(n);
        return new(n.Id.ToString(), n.EventType, n.AggregateType, n.AggregateId.ToString(), n.Channel, n.TemplateKey, n.TemplateVersion, n.Subject, n.RecipientMasked,
            n.State, n.Attempts, CatalogMapping.Iso(n.NextAttemptAt), Optional(n.LeaseUntil), Optional(n.DeliveredAt), n.LastError, Json(n.ContextJson),
            n.IdempotencyKey, CatalogMapping.Iso(n.CreatedAt), CatalogMapping.Iso(n.UpdatedAt));
    }

    internal static string? Optional(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;

    internal static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}

public sealed record WebhookDeliveryResponse(
    string Id, string SubscriptionId, string EventType, string EventId, JsonElement Payload, string State, int Attempts, string NextAttemptAt, string? LeaseUntil,
    string? DeliveredAt, int? StatusCode, string LastError, string CreatedAt, string UpdatedAt)
{
    public static WebhookDeliveryResponse From(WebhookDelivery w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return new(w.Id.ToString(), w.SubscriptionId.ToString(), w.EventType, w.EventId, NotificationResponse.Json(w.PayloadJson), w.State, w.Attempts,
            CatalogMapping.Iso(w.NextAttemptAt), NotificationResponse.Optional(w.LeaseUntil), NotificationResponse.Optional(w.DeliveredAt), w.StatusCode, w.LastError,
            CatalogMapping.Iso(w.CreatedAt), CatalogMapping.Iso(w.UpdatedAt));
    }
}

public sealed record DeliveryAttemptResponse(
    string Id, string TargetType, string TargetId, int Attempt, string Outcome, int? StatusCode, string Detail, int DurationMs, string CreatedAt, string UpdatedAt)
{
    public static DeliveryAttemptResponse From(DeliveryAttempt a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return new(a.Id.ToString(), a.TargetType, a.TargetId.ToString(), a.Attempt, a.Outcome, a.StatusCode, a.Detail, a.DurationMs, CatalogMapping.Iso(a.CreatedAt), CatalogMapping.Iso(a.UpdatedAt));
    }
}

public sealed record NotificationList(IReadOnlyList<NotificationResponse> Notifications);

public sealed record WebhookDeliveryList(IReadOnlyList<WebhookDeliveryResponse> WebhookDeliveries);

public sealed record DeliveryAttemptList(IReadOnlyList<DeliveryAttemptResponse> DeliveryAttempts);

/// <summary>Leituras do diagnóstico de entrega (lado Q). A escrita é de quem entrega (e-mail, webhook), fora deste módulo.</summary>
public interface IDeliveryLogQueries
{
    Task<IReadOnlyList<Notification>> ListNotificationsAsync(string? state, Guid? orderId, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<WebhookDelivery>> ListWebhookDeliveriesAsync(string? state, string? eventType, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryAttempt>> AttemptsOfAsync(string targetType, Guid targetId, int limit, CancellationToken cancellationToken);
}

public sealed record ListNotificationLogQuery(string? State, string? OrderId, int? Limit) : IQuery<NotificationList>;

public sealed record ListWebhookLogQuery(string? State, string? EventType, int? Limit) : IQuery<WebhookDeliveryList>;

public sealed record ListDeliveryAttemptsQuery(string TargetType, string Id) : IQuery<DeliveryAttemptList>;

internal sealed class ListNotificationLogValidator : AbstractValidator<ListNotificationLogQuery>
{
    public ListNotificationLogValidator()
    {
        RuleFor(x => x.State).Must(s => s is null || DeliveryStates.All.Contains(s)).WithMessage("state deve ser um de: " + string.Join(", ", DeliveryStates.All));
        RuleFor(x => x.Limit).InclusiveBetween(1, 200).When(x => x.Limit is not null);
    }
}

internal sealed class ListWebhookLogValidator : AbstractValidator<ListWebhookLogQuery>
{
    public ListWebhookLogValidator()
    {
        RuleFor(x => x.State).Must(s => s is null || DeliveryStates.All.Contains(s)).WithMessage("state deve ser um de: " + string.Join(", ", DeliveryStates.All));
        RuleFor(x => x.Limit).InclusiveBetween(1, 200).When(x => x.Limit is not null);
    }
}

internal sealed class DeliveryLogHandlers(IDeliveryLogQueries queries)
    : IQueryHandler<ListNotificationLogQuery, NotificationList>,
      IQueryHandler<ListWebhookLogQuery, WebhookDeliveryList>,
      IQueryHandler<ListDeliveryAttemptsQuery, DeliveryAttemptList>
{
    private const int DefaultLimit = 50;
    private const int AttemptsLimit = 50;

    public async Task<Result<NotificationList>> Handle(ListNotificationLogQuery request, CancellationToken cancellationToken)
    {
        // Id que não é de pedido nenhum não acha nada (lista vazia, não erro).
        if (request.OrderId is { Length: > 0 } text && !Guid.TryParse(text, out _))
        {
            return new NotificationList([]);
        }

        Guid? orderId = string.IsNullOrEmpty(request.OrderId) ? null : Guid.Parse(request.OrderId);
        var items = await queries.ListNotificationsAsync(request.State, orderId, request.Limit ?? DefaultLimit, cancellationToken);
        return new NotificationList([.. items.Select(NotificationResponse.From)]);
    }

    public async Task<Result<WebhookDeliveryList>> Handle(ListWebhookLogQuery request, CancellationToken cancellationToken)
    {
        var items = await queries.ListWebhookDeliveriesAsync(request.State, string.IsNullOrEmpty(request.EventType) ? null : request.EventType, request.Limit ?? DefaultLimit, cancellationToken);
        return new WebhookDeliveryList([.. items.Select(WebhookDeliveryResponse.From)]);
    }

    public async Task<Result<DeliveryAttemptList>> Handle(ListDeliveryAttemptsQuery request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.Id, out var id))
        {
            return new DeliveryAttemptList([]);
        }

        var items = await queries.AttemptsOfAsync(request.TargetType, id, AttemptsLimit, cancellationToken);
        return new DeliveryAttemptList([.. items.Select(DeliveryAttemptResponse.From)]);
    }
}
