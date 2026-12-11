using Floruna.SharedKernel;

namespace Floruna.Domain.Communications;

/// <summary><c>dead</c> é a fila de mortas: parou de tentar e precisa de gente olhando.</summary>
public static class DeliveryStates
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Dead = "dead";

    public static readonly IReadOnlyList<string> All = [Pending, Delivered, Failed, Dead];
}

public static class DeliveryTargets
{
    public const string Notification = "notification";
    public const string Webhook = "webhook";
}

public static class AttemptOutcomes
{
    public const string Delivered = "delivered";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Delivered, Failed];
}

/// <summary>
/// Uma mensagem devida a um cliente, com ciclo de entrega próprio. NÃO guarda PII: nem o endereço completo nem o corpo
/// renderizado. O destinatário é lido do pedido na hora do envio e aqui fica só a máscara, para o log operacional.
/// </summary>
public sealed class Notification : AggregateRoot<Guid>, ITenantOwned
{
    private Notification()
        : base(Guid.Empty)
    {
        EventType = AggregateType = Channel = TemplateKey = Subject = RecipientMasked = LastError = IdempotencyKey = string.Empty;
        State = DeliveryStates.Pending;
        ContextJson = "{}";
    }

    private Notification(
        TenantId tenantId, string eventType, Guid aggregateId, string templateKey, int templateVersion, string subject, string recipientMasked,
        string contextJson, string idempotencyKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        EventType = eventType;
        AggregateType = "order";
        AggregateId = aggregateId;
        Channel = "email";
        TemplateKey = templateKey;
        TemplateVersion = templateVersion;
        Subject = subject;
        RecipientMasked = recipientMasked;
        State = DeliveryStates.Pending;
        NextAttemptAt = now;
        LastError = string.Empty;
        ContextJson = contextJson;
        IdempotencyKey = idempotencyKey;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string EventType { get; private set; }

    public string AggregateType { get; private set; }

    public Guid AggregateId { get; private set; }

    public string Channel { get; private set; }

    public string TemplateKey { get; private set; }

    public int TemplateVersion { get; private set; }

    /// <summary>Assunto realmente enviado, para o log de entrega.</summary>
    public string Subject { get; private set; }

    /// <summary><c>an***@gmail.com</c>: identifica o destinatário sem repetir o endereço.</summary>
    public string RecipientMasked { get; private set; }

    public string State { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public DateTimeOffset? LeaseUntil { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    public string LastError { get; private set; }

    /// <summary>Referências operacionais para o reenvio (status, por exemplo), em JSON. Sem PII.</summary>
    public string ContextJson { get; private set; }

    public string IdempotencyKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Notification Create(
        TenantId tenantId, string eventType, Guid aggregateId, string templateKey, int templateVersion, string subject, string recipientMasked,
        string contextJson, string idempotencyKey, DateTimeOffset now) =>
        new(tenantId, eventType, aggregateId, templateKey, templateVersion, subject, recipientMasked, contextJson, idempotencyKey, now);
}

/// <summary>Uma entrega devida a um endpoint. É por assinatura, não por evento: um parceiro fora do ar não segura a entrega do outro.</summary>
public sealed class WebhookDelivery : AggregateRoot<Guid>, ITenantOwned
{
    private WebhookDelivery()
        : base(Guid.Empty)
    {
        EventType = EventId = LastError = string.Empty;
        PayloadJson = "{}";
        State = DeliveryStates.Pending;
    }

    private WebhookDelivery(TenantId tenantId, Guid subscriptionId, string eventType, string eventId, string payloadJson, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        SubscriptionId = subscriptionId;
        EventType = eventType;
        EventId = eventId;
        PayloadJson = payloadJson;
        State = DeliveryStates.Pending;
        NextAttemptAt = now;
        LastError = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid SubscriptionId { get; private set; }

    public string EventType { get; private set; }

    /// <summary>Id do evento de origem: é ele que torna a entrega idempotente.</summary>
    public string EventId { get; private set; }

    public string PayloadJson { get; private set; }

    public string State { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public DateTimeOffset? LeaseUntil { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    public int? StatusCode { get; private set; }

    public string LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Tentativas até a entrega ir para <c>dead</c> (mesmo limite do Nest).</summary>
    public const int MaxAttempts = 6;

    private static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    public static WebhookDelivery Create(TenantId tenantId, Guid subscriptionId, string eventType, string eventId, string payloadJson, DateTimeOffset now) =>
        new(tenantId, subscriptionId, eventType, eventId, payloadJson, now);

    /// <summary>Espera antes da próxima tentativa: 30 s · 2ⁿ⁻¹, teto de 1 h.</summary>
    public static TimeSpan BackoffAfter(int attempts) =>
        TimeSpan.FromTicks(Math.Min(BaseBackoff.Ticks * (1L << Math.Clamp(attempts - 1, 0, 20)), MaxBackoff.Ticks));

    public void MarkDelivered(int statusCode, DateTimeOffset now)
    {
        State = DeliveryStates.Delivered;
        StatusCode = statusCode;
        DeliveredAt = now;
        LeaseUntil = null;
        LastError = string.Empty;
        UpdatedAt = now;
    }

    /// <summary>Falha de uma tentativa. Devolve <c>true</c> quando desistiu (foi para <c>dead</c>).</summary>
    public bool MarkFailed(string error, int? statusCode, DateTimeOffset now, bool giveUp = false)
    {
        var dead = giveUp || Attempts >= MaxAttempts;
        State = dead ? DeliveryStates.Dead : DeliveryStates.Failed;
        StatusCode = statusCode;
        LastError = error.Length > 300 ? error[..300] : error;
        NextAttemptAt = now + BackoffAfter(Attempts);
        LeaseUntil = null;
        UpdatedAt = now;
        return dead;
    }
}

/// <summary>
/// Registro append-only de cada tentativa de entrega: responde "mandamos ou não, e o que o outro lado disse". O detalhe
/// guarda a resposta sanitizada e truncada (log de entrega não é lugar para token nem corpo inteiro do parceiro).
/// </summary>
public sealed class DeliveryAttempt : Entity<Guid>, ITenantOwned
{
    public const int MaxDetail = 300;

    private DeliveryAttempt()
        : base(Guid.Empty)
    {
        TargetType = Detail = string.Empty;
        Outcome = AttemptOutcomes.Failed;
    }

    private DeliveryAttempt(TenantId tenantId, string targetType, Guid targetId, int attempt, string outcome, int? statusCode, string detail, int durationMs, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        TargetType = targetType;
        TargetId = targetId;
        Attempt = attempt;
        Outcome = outcome;
        StatusCode = statusCode;
        Detail = detail.Length > MaxDetail ? detail[..MaxDetail] : detail;
        DurationMs = durationMs;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string TargetType { get; private set; }

    public Guid TargetId { get; private set; }

    public int Attempt { get; private set; }

    public string Outcome { get; private set; }

    public int? StatusCode { get; private set; }

    public string Detail { get; private set; }

    public int DurationMs { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static DeliveryAttempt Record(
        TenantId tenantId, string targetType, Guid targetId, int attempt, string outcome, int? statusCode, string? detail, int durationMs, DateTimeOffset now) =>
        new(tenantId, targetType, targetId, attempt, outcome, statusCode, detail ?? string.Empty, durationMs, now);
}
