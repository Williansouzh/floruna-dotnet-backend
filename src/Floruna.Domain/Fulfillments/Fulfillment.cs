using Floruna.SharedKernel;

namespace Floruna.Domain.Fulfillments;

public static class FulfillmentMethods
{
    public const string Delivery = "entrega";
    public const string Pickup = "retirada";

    public static readonly IReadOnlyList<string> All = [Delivery, Pickup];
}

/// <summary>
/// Eixo de execução, independente do estado comercial do pedido:
/// <c>unassigned → scheduled → out_for_delivery → delivered</c>, com <c>failed</c> e <c>cancelled</c> como saídas.
/// Retirada não passa por <c>out_for_delivery</c>: quem retira vem até a loja.
/// </summary>
public static class FulfillmentStates
{
    public const string Unassigned = "unassigned";
    public const string Scheduled = "scheduled";
    public const string OutForDelivery = "out_for_delivery";
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All = [Unassigned, Scheduled, OutForDelivery, Delivered, Failed, Cancelled];

    /// <summary>Destino → estados de origem aceitos (mesma tabela do Nest). <c>unassigned</c> não é destino de ninguém.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Sources = new Dictionary<string, IReadOnlyList<string>>
    {
        [Unassigned] = [],
        [Scheduled] = [Unassigned, Failed],
        [OutForDelivery] = [Scheduled],
        [Delivered] = [Scheduled, OutForDelivery],
        [Failed] = [Scheduled, OutForDelivery],
        [Cancelled] = [Unassigned, Scheduled, OutForDelivery, Failed],
    };

    /// <summary>Estado do pedido → o que a execução passa a ser quando o operador move o PEDIDO.</summary>
    public static string? FromOrderStatus(string orderStatus) => orderStatus switch
    {
        "em_preparo" => Scheduled,
        "em_entrega" => OutForDelivery,
        "entregue" => Delivered,
        "cancelado" => Cancelled,
        _ => null,
    };

    /// <summary>O caminho inverso: o que a execução significa para o pedido quando o operador move a EXECUÇÃO.</summary>
    public static string? ToOrderStatus(string state) => state switch
    {
        OutForDelivery => "em_entrega",
        Delivered => "entregue",
        _ => null,
    };
}

public static class DeliveryTaskStates
{
    public const string Open = "open";
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public static class FulfillmentErrors
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Execução não encontrada.");
    public static readonly Error PickupDoesNotDispatch = Error.Conflict("CONFLICT", "Retirada não sai para entrega: o cliente busca na loja.");

    public static Error InvalidTransition(string from, string to) => Error.Conflict("CONFLICT", $"Não é possível ir de \"{from}\" para \"{to}\".");
}

/// <summary>Item do pedido coberto por esta execução (entrega parcial é possível).</summary>
public sealed record FulfillmentLine(string ProductId, string Name, int Quantity);

/// <summary>Promessa congelada que esta execução precisa cumprir; <c>Fee</c> em centavos.</summary>
public sealed record FulfillmentPromise(string? Date, string? Window, string? ZoneName, long Fee);

/// <summary>Comando de transição: o que mover, com a chave que torna o reenvio inofensivo.</summary>
public sealed record FulfillmentCommand(
    string TargetState, string? ExpectedState, string IdempotencyKey, string? Reason, string? Courier, string? TrackingCode,
    string ActorType, string ActorId, string ActorRole);

/// <summary>Última milha: quem saiu com o pedido e o que aconteceu. Guarda tentativas, porque a segunda não é um pedido novo. Não guarda endereço (já está no pedido).</summary>
public sealed class DeliveryTask : Entity<Guid>, ITenantOwned
{
    private DeliveryTask()
        : base(Guid.Empty)
    {
        State = DeliveryTaskStates.Open;
        Courier = TrackingCode = FailureReason = string.Empty;
    }

    internal DeliveryTask(TenantId tenantId, Guid fulfillmentId, Guid orderId, string courier, string trackingCode, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        FulfillmentId = fulfillmentId;
        OrderId = orderId;
        State = DeliveryTaskStates.Open;
        Courier = courier;
        TrackingCode = trackingCode;
        FailureReason = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid FulfillmentId { get; private set; }

    public Guid OrderId { get; private set; }

    public string State { get; private set; }

    public string Courier { get; private set; }

    public string TrackingCode { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset? LastAttemptAt { get; private set; }

    public string FailureReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsOpen => State == DeliveryTaskStates.Open;

    /// <summary>Fecha a tarefa registrando o desfecho e a tentativa.</summary>
    internal void Close(string outcome, string failureReason, DateTimeOffset now)
    {
        State = outcome;
        FailureReason = failureReason;
        LastAttemptAt = now;
        UpdatedAt = now;
        Attempts++;
    }
}

/// <summary>
/// Fato append-only de uma transição aceita. A tabela é transversal: pagamento, produção e execução podem adotar o
/// mesmo contrato sem compartilhar suas tabelas de estados. A chave de idempotência é única por agregado.
/// </summary>
public sealed class StateTransition : Entity<Guid>, ITenantOwned
{
    public const string CommandVersion = "state-transition/v1";

    private StateTransition()
        : base(Guid.Empty)
    {
        AggregateType = AggregateId = FromState = ToState = IdempotencyKey = ActorType = ActorId = ActorRole = Reason = CorrelationId = string.Empty;
        ContractVersion = CommandVersion;
    }

    private StateTransition(TenantId tenantId, string aggregateType, Guid aggregateId, string from, string to, FulfillmentCommand command, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        AggregateType = aggregateType;
        AggregateId = aggregateId.ToString();
        FromState = from;
        ToState = to;
        ExpectedState = command.ExpectedState;
        IdempotencyKey = command.IdempotencyKey;
        ContractVersion = CommandVersion;
        ActorType = command.ActorType;
        ActorId = command.ActorId;
        ActorRole = command.ActorRole;
        Reason = Truncate(command.Reason ?? string.Empty, 300);
        CorrelationId = command.IdempotencyKey;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string AggregateType { get; private set; }

    public string AggregateId { get; private set; }

    public string FromState { get; private set; }

    public string ToState { get; private set; }

    public string? ExpectedState { get; private set; }

    public string IdempotencyKey { get; private set; }

    public string ContractVersion { get; private set; }

    public string ActorType { get; private set; }

    public string ActorId { get; private set; }

    public string ActorRole { get; private set; }

    public string Reason { get; private set; }

    public string CorrelationId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static StateTransition For(TenantId tenantId, Guid fulfillmentId, string from, FulfillmentCommand command, DateTimeOffset now) =>
        new(tenantId, "fulfillment", fulfillmentId, from, command.TargetState, command, now);

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;
}

/// <summary>Resultado de mover uma execução: o fato da transição e a tarefa de última milha tocada (se houve).</summary>
public sealed record FulfillmentMove(StateTransition Transition, DeliveryTask? NewTask, DeliveryTask? ClosedTask);

/// <summary>
/// Execução de um pedido. Existe separada do pedido porque entregar é um trabalho com vida própria: pode ser agendado,
/// sair, falhar e voltar a ser agendado sem que a venda mude de estado. Enquanto o pedido seguir como leitura oficial,
/// os dois eixos andam sincronizados.
/// </summary>
public sealed class Fulfillment : AggregateRoot<Guid>, ITenantOwned
{
    private Fulfillment()
        : base(Guid.Empty)
    {
        Method = FulfillmentMethods.Pickup;
        State = FulfillmentStates.Unassigned;
        Lines = [];
        FailureReason = string.Empty;
    }

    private Fulfillment(TenantId tenantId, Guid orderId, string method, IEnumerable<FulfillmentLine> lines, FulfillmentPromise? promise, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        OrderId = orderId;
        Method = method;
        State = FulfillmentStates.Unassigned;
        Lines = [.. lines.Select(l => l with { })];
        Promise = promise;
        ScheduledFor = DateOnly.TryParseExact(promise?.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
            ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : null;
        FailureReason = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public string Method { get; private set; }

    public string State { get; private set; }

    /// <summary>Contador de transições: duas telas abertas no mesmo pedido não despacham duas vezes.</summary>
    public int Version { get; private set; }

    public List<FulfillmentLine> Lines { get; private set; }

    public FulfillmentPromise? Promise { get; private set; }

    public DateTimeOffset? ScheduledFor { get; private set; }

    public DateTimeOffset? DispatchedAt { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    /// <summary>Motivo sanitizado da última falha de execução.</summary>
    public string FailureReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Fulfillment CreateForOrder(
        TenantId tenantId, Guid orderId, string method, IEnumerable<FulfillmentLine> lines, FulfillmentPromise? promise, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var fulfillment = new Fulfillment(tenantId, orderId, method, lines, promise, now);
        fulfillment.Raise(fulfillment.Event("fulfillment.created", now));
        return fulfillment;
    }

    /// <summary>
    /// Move a execução. <paramref name="openTask"/> é a tarefa de última milha aberta, se existir. A chave de idempotência
    /// precisa ter sido conferida por quem chama (reenvio nem chega aqui).
    /// </summary>
    public Result<FulfillmentMove> Transition(FulfillmentCommand command, DeliveryTask? openTask, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TargetState == FulfillmentStates.OutForDelivery && Method != FulfillmentMethods.Delivery)
        {
            return FulfillmentErrors.PickupDoesNotDispatch;
        }

        IReadOnlyList<string> sources = command.ExpectedState is { } expected ? [expected] : FulfillmentStates.Sources[command.TargetState];
        if (!sources.Contains(State))
        {
            return FulfillmentErrors.InvalidTransition(State, command.TargetState);
        }

        var from = State;
        State = command.TargetState;
        Version++;
        UpdatedAt = now;
        switch (command.TargetState)
        {
            case FulfillmentStates.OutForDelivery:
                DispatchedAt = now;
                break;
            case FulfillmentStates.Delivered:
                DeliveredAt = now;
                break;
            case FulfillmentStates.Failed:
                FailureReason = Truncate(command.Reason ?? string.Empty, 300);
                break;
        }

        var (newTask, closedTask) = SyncTask(command, openTask, now);
        Raise(Event(EventOf(command.TargetState), now));
        return new FulfillmentMove(StateTransition.For(TenantId, Id, from, command, now), newTask, closedTask);
    }

    /// <summary>A tarefa de última milha nasce no despacho e fecha no desfecho.</summary>
    private (DeliveryTask? New, DeliveryTask? Closed) SyncTask(FulfillmentCommand command, DeliveryTask? open, DateTimeOffset now)
    {
        if (command.TargetState == FulfillmentStates.OutForDelivery)
        {
            return open is not null ? (null, null) : (new DeliveryTask(TenantId, Id, OrderId, command.Courier ?? string.Empty, command.TrackingCode ?? string.Empty, now), null);
        }

        if (command.TargetState is not (FulfillmentStates.Delivered or FulfillmentStates.Failed or FulfillmentStates.Cancelled) || open is null)
        {
            return (null, null);
        }

        open.Close(command.TargetState, command.TargetState == FulfillmentStates.Failed ? Truncate(command.Reason ?? string.Empty, 300) : string.Empty, now);
        return (null, open);
    }

    private static string EventOf(string state) => state switch
    {
        FulfillmentStates.Scheduled => "fulfillment.scheduled",
        FulfillmentStates.OutForDelivery => "fulfillment.dispatched",
        FulfillmentStates.Delivered => "fulfillment.delivered",
        FulfillmentStates.Failed => "fulfillment.failed",
        _ => "fulfillment.cancelled",
    };

    private FulfillmentEvent Event(string type, DateTimeOffset now) =>
        new(type, Id, TenantId, OrderId, Method, State, Version, ScheduledFor, DispatchedAt, DeliveredAt, Lines.Count, now);

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;
}

/// <summary>
/// Evento de execução (<c>fulfillment.created/scheduled/dispatched/delivered/failed/cancelled</c>). Leva quando a entrega
/// saiu e quando concluiu: é o que permite medir pontualidade sem consultar o pedido.
/// </summary>
public sealed record FulfillmentEvent(
    string Type, Guid FulfillmentId, TenantId TenantId, Guid OrderId, string Method, string State, int Version, DateTimeOffset? ScheduledFor,
    DateTimeOffset? DispatchedAt, DateTimeOffset? DeliveredAt, int LineCount, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

public interface IFulfillmentRepository
{
    void Add(Fulfillment fulfillment);

    void Add(DeliveryTask task);

    void Add(StateTransition transition);

    Task<Fulfillment?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Trava a linha (exige transação): dois operadores não movem a mesma execução ao mesmo tempo.</summary>
    Task<Fulfillment?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<Fulfillment?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    Task<DeliveryTask?> GetOpenTaskAsync(Guid fulfillmentId, CancellationToken cancellationToken);

    Task<bool> TransitionRecordedAsync(Guid fulfillmentId, string idempotencyKey, CancellationToken cancellationToken);

    Task<IReadOnlyList<Fulfillment>> ListAsync(string? state, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryTask>> ListTasksAsync(Guid fulfillmentId, CancellationToken cancellationToken);
}
