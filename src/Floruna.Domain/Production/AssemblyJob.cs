using Floruna.Domain.Inventory;
using Floruna.SharedKernel;

namespace Floruna.Domain.Production;

public static class AssemblyStates
{
    public const string Planned = "planned";
    public const string Allocated = "allocated";
    public const string Assembling = "assembling";
    public const string Ready = "ready";
    public const string Blocked = "blocked";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All = [Planned, Allocated, Assembling, Ready, Blocked, Cancelled];

    /// <summary>Estados que o operador comanda direto (separar material tem rota própria).</summary>
    public static readonly IReadOnlyList<string> Operator = [Assembling, Ready, Blocked, Cancelled];

    /// <summary>Estado de destino → estados de origem permitidos (mesma tabela do Nest).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Sources = new Dictionary<string, IReadOnlyList<string>>
    {
        [Planned] = [Blocked],
        [Allocated] = [Planned, Blocked],
        [Assembling] = [Allocated],
        [Ready] = [Assembling],
        [Blocked] = [Planned, Allocated, Assembling],
        [Cancelled] = [Planned, Allocated, Assembling, Blocked],
    };
}

public static class WasteReasons
{
    public static readonly IReadOnlyList<string> All = ["quebra", "murcha", "aparo", "sobra", "erro_montagem", "outro"];
}

public static class AllocationStates
{
    public const string Held = "held";
    public const string Consumed = "consumed";
    public const string Released = "released";
}

/// <summary>Linha da receita congelada no pedido, replicada para a bancada.</summary>
public sealed record AssemblyJobLine(string InventoryItemId, decimal QuantityPerUnit, string Unit, decimal ExpectedWastePercent, bool Required, string? FlexibleGroup);

public static class ProductionErrors
{
    public static readonly Error JobNotFound = Error.NotFound("NOT_FOUND", "Job de montagem não encontrado.");
    public static readonly Error NotAssembling = Error.Conflict("CONFLICT", "Só é possível registrar consumo com a montagem em andamento.");

    public static Error CannotAllocateAgain(string state) => Error.Conflict("CONFLICT", $"Job em \"{state}\" não pode separar material de novo.");

    public static Error InvalidTransition(string from, string to) => Error.Conflict("CONFLICT", $"Não é possível ir de \"{from}\" para \"{to}\".");

    public static Error LotsDoNotCover(int quantity, int shortfall) =>
        Error.Conflict("CONFLICT", $"Os lotes disponíveis não cobrem {quantity} unidade(s) do material: faltam {shortfall}.");
}

/// <summary>
/// Unidade de trabalho da bancada (D-014): um item composto de um pedido. A receita vem <b>congelada do pedido</b>:
/// republicar a composição amanhã não muda o que a florista já começou a montar hoje.
/// Fila: <c>planned → allocated → assembling → ready</c>, com <c>blocked</c> e <c>cancelled</c> como saídas.
/// </summary>
public sealed class AssemblyJob : AggregateRoot<Guid>, ITenantOwned
{
    private AssemblyJob()
        : base(Guid.Empty)
    {
        ProductName = BlockedReason = string.Empty;
        State = AssemblyStates.Planned;
        Lines = [];
    }

    private AssemblyJob(
        TenantId tenantId, Guid orderId, int orderItemIndex, string? variantId, string productName, int quantity,
        Guid compositionVersionId, int compositionVersion, IEnumerable<AssemblyJobLine> lines, string? dueDate, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        OrderId = orderId;
        OrderItemIndex = orderItemIndex;
        VariantId = variantId;
        ProductName = productName;
        Quantity = quantity;
        CompositionVersionId = compositionVersionId;
        CompositionVersion = compositionVersion;
        Lines = [.. lines];
        State = AssemblyStates.Planned;
        DueDate = dueDate;
        BlockedReason = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    /// <summary>Posição do item no pedido: é o que torna o job único e reencontrável.</summary>
    public int OrderItemIndex { get; private set; }

    public string? VariantId { get; private set; }

    public string ProductName { get; private set; }

    public int Quantity { get; private set; }

    public Guid CompositionVersionId { get; private set; }

    public int CompositionVersion { get; private set; }

    public List<AssemblyJobLine> Lines { get; private set; }

    public string State { get; private set; }

    /// <summary>Contador de transições (cada mudança de estado soma 1).</summary>
    public int Version { get; private set; }

    /// <summary>Data prometida (AAAA-MM-DD): ordena a fila da bancada.</summary>
    public string? DueDate { get; private set; }

    public DateTimeOffset? AllocatedAt { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? ReadyAt { get; private set; }

    public string BlockedReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<AssemblyJob> Plan(
        TenantId tenantId, Guid orderId, int orderItemIndex, string? variantId, string productName, int quantity,
        Guid compositionVersionId, int compositionVersion, IEnumerable<AssemblyJobLine> lines, string? dueDate, DateTimeOffset now)
    {
        if (quantity < 1 || orderItemIndex < 0 || string.IsNullOrWhiteSpace(productName))
        {
            return Error.Validation("VALIDATION_ERROR", "Job de montagem inválido: informe produto, quantidade e posição do item.");
        }

        var job = new AssemblyJob(tenantId, orderId, orderItemIndex, variantId, productName.Trim(), quantity, compositionVersionId, compositionVersion, lines, dueDate, now);
        job.Raise(job.Changed("assembly.planned", now));
        return job;
    }

    /// <summary>Só os estados de origem da tabela chegam ao destino; repetir o estado atual é um no-op.</summary>
    public Result MoveTo(string target, string reason, DateTimeOffset now)
    {
        if (State == target)
        {
            return Result.Success();
        }

        if (!AssemblyStates.Sources.TryGetValue(target, out var sources) || !sources.Contains(State))
        {
            return ProductionErrors.InvalidTransition(State, target);
        }

        var previous = State;
        State = target;
        Version++;
        UpdatedAt = now;
        BlockedReason = target == AssemblyStates.Blocked ? Truncate(reason, 300) : string.Empty;
        switch (target)
        {
            case AssemblyStates.Allocated:
                AllocatedAt = now;
                break;
            case AssemblyStates.Assembling:
                StartedAt = now;
                break;
            case AssemblyStates.Ready:
                ReadyAt = now;
                break;
        }

        Raise(Changed(EventOf(target), now) with { Previous = previous });
        return Result.Success();
    }

    /// <summary>Evento com o corpo do contrato do Nest (<c>assembly.*</c>).</summary>
    private AssemblyJobChanged Changed(string type, DateTimeOffset now) => new(Id, TenantId, OrderId, type, State, Version, now)
    {
        OrderItemIndex = OrderItemIndex,
        Quantity = Quantity,
        DueDate = DueDate,
        CompositionVersionId = CompositionVersionId,
        LineCount = Lines.Count,
    };

    private static string EventOf(string state) => state switch
    {
        AssemblyStates.Allocated => "assembly.allocated",
        AssemblyStates.Assembling => "assembly.started",
        AssemblyStates.Ready => "assembly.ready",
        AssemblyStates.Blocked => "assembly.blocked",
        _ => "assembly.cancelled",
    };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public sealed record AssemblyJobChanged(Guid JobId, TenantId TenantId, Guid OrderId, string Type, string State, int Version, DateTimeOffset OccurredAt)
    : DomainEvent(OccurredAt)
{
    public string? Previous { get; init; }

    public int OrderItemIndex { get; init; }

    public int Quantity { get; init; }

    public string? DueDate { get; init; }

    public Guid CompositionVersionId { get; init; }

    public int LineCount { get; init; }
}

/// <summary>
/// Material separado para um job: a ponte entre a receita e o estoque. Separar não é gastar — enquanto
/// <c>held</c>, a quantidade fica reservada e some do saldo projetado dos outros jobs.
/// </summary>
public sealed class MaterialAllocation : Entity<Guid>, ITenantOwned
{
    private MaterialAllocation()
        : base(Guid.Empty)
    {
        State = AllocationStates.Held;
        IdempotencyKey = string.Empty;
    }

    public MaterialAllocation(TenantId tenantId, Guid jobId, Guid inventoryItemId, decimal quantity, bool held, string idempotencyKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        JobId = jobId;
        InventoryItemId = inventoryItemId;
        Quantity = quantity;
        ReservedQuantity = held ? (int)Math.Ceiling(quantity) : 0;
        State = held ? AllocationStates.Held : AllocationStates.Released;
        IdempotencyKey = idempotencyKey;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid JobId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    /// <summary>Quantidade planejada, já com a perda esperada da receita.</summary>
    public decimal Quantity { get; private set; }

    /// <summary>Quanto está reservado no saldo (inteiro, arredondado para cima); zero quando não coube.</summary>
    public int ReservedQuantity { get; private set; }

    public string State { get; private set; }

    public string IdempotencyKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsHeld => State == AllocationStates.Held;

    /// <summary>Nova tentativa de reservar (job bloqueado que volta à fila): só faz sentido se estava liberada.</summary>
    public void Hold(DateTimeOffset now)
    {
        ReservedQuantity = (int)Math.Ceiling(Quantity);
        State = AllocationStates.Held;
        UpdatedAt = now;
    }

    public void MarkConsumed(DateTimeOffset now)
    {
        if (State == AllocationStates.Held)
        {
            State = AllocationStates.Consumed;
            UpdatedAt = now;
        }
    }

    public void Release(DateTimeOffset now)
    {
        if (State == AllocationStates.Held)
        {
            State = AllocationStates.Released;
            ReservedQuantity = 0;
            UpdatedAt = now;
        }
    }
}

/// <summary>Material realmente gasto por um job. Append-only: consumo é fato, não se edita.</summary>
public sealed class MaterialConsumption : Entity<Guid>, ITenantOwned
{
    private MaterialConsumption()
        : base(Guid.Empty)
    {
        IdempotencyKey = string.Empty;
    }

    public MaterialConsumption(TenantId tenantId, Guid jobId, Guid inventoryItemId, int quantity, decimal expectedQuantity, long totalCostCents, string idempotencyKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        JobId = jobId;
        InventoryItemId = inventoryItemId;
        Quantity = quantity;
        ExpectedQuantity = expectedQuantity;
        TotalCostCents = totalCostCents;
        IdempotencyKey = idempotencyKey;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid JobId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    public int Quantity { get; private set; }

    /// <summary>Quanto a receita previa; a diferença é o yield real da bancada.</summary>
    public decimal ExpectedQuantity { get; private set; }

    /// <summary>Custo dos lotes consumidos, em centavos.</summary>
    public long TotalCostCents { get; private set; }

    public string IdempotencyKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

/// <summary>Perda registrada na bancada, com causa estruturada. A baixa é real: sai do lote e o custo perdido fica visível.</summary>
public sealed class WasteRecord : Entity<Guid>, ITenantOwned
{
    private WasteRecord()
        : base(Guid.Empty)
    {
        Reason = ActorId = Note = IdempotencyKey = string.Empty;
    }

    public WasteRecord(
        TenantId tenantId, Guid? jobId, Guid inventoryItemId, int quantity, string reason, long totalCostCents, string actorId, string note, string idempotencyKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        JobId = jobId;
        InventoryItemId = inventoryItemId;
        Quantity = quantity;
        Reason = reason;
        TotalCostCents = totalCostCents;
        ActorId = actorId;
        Note = note.Length <= 300 ? note : note[..300];
        IdempotencyKey = idempotencyKey;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid? JobId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    public int Quantity { get; private set; }

    public string Reason { get; private set; }

    public long TotalCostCents { get; private set; }

    public string ActorId { get; private set; }

    public string Note { get; private set; }

    public string IdempotencyKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

/// <summary>Resultado de baixar material pelos lotes (FEFO): quanto saiu e quanto custou.</summary>
public sealed record MaterialWithdrawal(int Quantity, long TotalCostCents);

public interface IProductionRepository
{
    void Add(AssemblyJob job);

    void Add(MaterialAllocation allocation);

    void Add(MaterialConsumption consumption);

    void Add(WasteRecord waste);

    Task<AssemblyJob?> GetJobAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Trava a linha do job (exige transação): comandos concorrentes no mesmo job se enfileiram.</summary>
    Task<AssemblyJob?> GetJobForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<AssemblyJob?> GetJobByOrderItemAsync(Guid orderId, int orderItemIndex, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaterialAllocation>> GetAllocationsAsync(Guid jobId, CancellationToken cancellationToken);

    Task<WasteRecord?> GetWasteByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Trava o item (exige transação) e devolve o saldo projetado: soma dos lotes não vencidos menos o que as separações
    /// retidas já seguram. Quem separa material do mesmo item espera a vez, então ninguém reserva o mesmo saldo duas vezes.
    /// </summary>
    Task<int> LockItemAndGetAvailableAsync(Guid inventoryItemId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Lotes do item com saldo (rastreados), para a baixa FEFO. Trava o item (exige transação).</summary>
    Task<IReadOnlyList<InventoryLot>> GetLotsForWithdrawalAsync(Guid inventoryItemId, CancellationToken cancellationToken);
}
