using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Inventory;
using Floruna.Domain.Production;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Production;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record AssemblyJobLineResponse(string InventoryItemId, decimal QuantityPerUnit, string Unit, decimal ExpectedWastePercent, bool Required, string? FlexibleGroup);

public sealed record AssemblyJobResponse(
    string Id, string OrderId, int OrderItemIndex, string? VariantId, string ProductName, int Quantity, string CompositionVersionId, int CompositionVersion,
    IReadOnlyList<AssemblyJobLineResponse> Lines, string State, int Version, string? DueDate, string? AllocatedAt, string? StartedAt, string? ReadyAt,
    string BlockedReason, string CreatedAt, string UpdatedAt)
{
    public static AssemblyJobResponse From(AssemblyJob j)
    {
        ArgumentNullException.ThrowIfNull(j);
        return new(j.Id.ToString(), j.OrderId.ToString(), j.OrderItemIndex, j.VariantId, j.ProductName, j.Quantity, j.CompositionVersionId.ToString(), j.CompositionVersion,
            [.. j.Lines.Select(l => new AssemblyJobLineResponse(l.InventoryItemId, l.QuantityPerUnit, l.Unit, l.ExpectedWastePercent, l.Required, l.FlexibleGroup))],
            j.State, j.Version, j.DueDate, Optional(j.AllocatedAt), Optional(j.StartedAt), Optional(j.ReadyAt), j.BlockedReason,
            CatalogMapping.Iso(j.CreatedAt), CatalogMapping.Iso(j.UpdatedAt));
    }

    private static string? Optional(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

public sealed record MaterialAllocationResponse(
    string Id, string JobId, string InventoryItemId, decimal Quantity, string State, string? ReservationId, string IdempotencyKey, string CreatedAt, string UpdatedAt)
{
    public static MaterialAllocationResponse From(MaterialAllocation a)
    {
        ArgumentNullException.ThrowIfNull(a);
        // A reserva é a própria separação (não há tabela à parte): o id dela é o da alocação enquanto estiver retida.
        return new(a.Id.ToString(), a.JobId.ToString(), a.InventoryItemId.ToString(), a.Quantity, a.State, a.IsHeld || a.State == AllocationStates.Consumed ? a.Id.ToString() : null,
            a.IdempotencyKey, CatalogMapping.Iso(a.CreatedAt), CatalogMapping.Iso(a.UpdatedAt));
    }
}

public sealed record MaterialConsumptionResponse(
    string Id, string JobId, string InventoryItemId, int Quantity, decimal ExpectedQuantity, long TotalCost, string? MovementId, string IdempotencyKey, string CreatedAt)
{
    public static MaterialConsumptionResponse From(MaterialConsumption c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id.ToString(), c.JobId.ToString(), c.InventoryItemId.ToString(), c.Quantity, c.ExpectedQuantity, c.TotalCostCents, null, c.IdempotencyKey, CatalogMapping.Iso(c.CreatedAt));
    }
}

public sealed record WasteRecordResponse(
    string Id, string? JobId, string InventoryItemId, int Quantity, string Reason, long TotalCost, string? MovementId, string ActorId, string Note, string IdempotencyKey, string CreatedAt)
{
    public static WasteRecordResponse From(WasteRecord w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return new(w.Id.ToString(), w.JobId?.ToString(), w.InventoryItemId.ToString(), w.Quantity, w.Reason, w.TotalCostCents, null, w.ActorId, w.Note, w.IdempotencyKey, CatalogMapping.Iso(w.CreatedAt));
    }
}

public sealed record AssemblyJobEnvelope(AssemblyJobResponse AssemblyJob);

public sealed record AssemblyJobList(IReadOnlyList<AssemblyJobResponse> AssemblyJobs);

public sealed record AssemblyJobReport(
    AssemblyJobResponse AssemblyJob, IReadOnlyList<MaterialAllocationResponse> MaterialAllocations,
    IReadOnlyList<MaterialConsumptionResponse> MaterialConsumptions, IReadOnlyList<WasteRecordResponse> WasteRecords);

public sealed record ConsumeResult(AssemblyJobResponse AssemblyJob, int Consumed, long TotalCost);

public sealed record WasteEnvelope(WasteRecordResponse WasteRecord);

/// <summary>Leituras (lado Q do CQRS).</summary>
public interface IProductionQueries
{
    /// <summary>Fila da bancada: data prometida primeiro (sem data antes das demais, como no Mongo), depois ordem de chegada. Até 200.</summary>
    Task<IReadOnlyList<AssemblyJobResponse>> ListJobsAsync(string? state, string? dueDate, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaterialAllocationResponse>> AllocationsAsync(Guid jobId, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaterialConsumptionResponse>> ConsumptionsAsync(Guid jobId, CancellationToken cancellationToken);

    Task<IReadOnlyList<WasteRecordResponse>> WasteAsync(Guid jobId, CancellationToken cancellationToken);
}

public sealed record ListAssemblyJobsQuery(string? State, string? DueDate) : IQuery<AssemblyJobList>;

public sealed record GetAssemblyJobQuery(Guid Id) : IQuery<AssemblyJobReport>;

internal sealed partial class ListAssemblyJobsValidator : AbstractValidator<ListAssemblyJobsQuery>
{
    public ListAssemblyJobsValidator()
    {
        RuleFor(x => x.State).Must(s => AssemblyStates.All.Contains(s!)).When(x => x.State is not null)
            .WithMessage("state deve ser um de: " + string.Join(", ", AssemblyStates.All));
        RuleFor(x => x.DueDate).Matches(DatePattern()).When(x => x.DueDate is not null).WithMessage("Use o formato AAAA-MM-DD.");
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DatePattern();
}

internal sealed class ProductionQueryHandlers(IProductionQueries queries, IProductionRepository production)
    : IQueryHandler<ListAssemblyJobsQuery, AssemblyJobList>,
      IQueryHandler<GetAssemblyJobQuery, AssemblyJobReport>
{
    public async Task<Result<AssemblyJobList>> Handle(ListAssemblyJobsQuery request, CancellationToken cancellationToken) =>
        new AssemblyJobList(await queries.ListJobsAsync(request.State, request.DueDate, cancellationToken));

    public async Task<Result<AssemblyJobReport>> Handle(GetAssemblyJobQuery request, CancellationToken cancellationToken)
    {
        var job = await production.GetJobAsync(request.Id, cancellationToken);
        if (job is null)
        {
            return ProductionErrors.JobNotFound;
        }

        return new AssemblyJobReport(
            AssemblyJobResponse.From(job),
            await queries.AllocationsAsync(job.Id, cancellationToken),
            await queries.ConsumptionsAsync(job.Id, cancellationToken),
            await queries.WasteAsync(job.Id, cancellationToken));
    }
}

// ── Comandos ──

/// <summary>Quem está agindo (o consumo e a perda guardam o id de quem registrou).</summary>
public sealed record ProductionActor(Guid UserId);

public sealed record AllocateAssemblyJobCommand(Guid Id) : ICommand<AssemblyJobEnvelope>;

public sealed record ConsumeAssemblyJobCommand(Guid Id) : ICommand<ConsumeResult>;

public sealed record RecordWasteCommand(Guid JobId, string? InventoryItemId, decimal? Quantity, string? Reason, string? Note, string? IdempotencyKey, ProductionActor Actor)
    : ICommand<WasteEnvelope>;

public sealed record TransitionAssemblyJobCommand(Guid Id, string? TargetState, string? Reason) : ICommand<AssemblyJobEnvelope>;

/// <summary>
/// Planeja o job de um item composto do pedido (idempotente por pedido + posição do item). É o ponto de integração com o
/// checkout: a criação de jobs a partir do pedido ainda não está ligada (ver o relatório do porte).
/// </summary>
public sealed record PlanAssemblyJobCommand(
    Guid OrderId, int OrderItemIndex, string? VariantId, string ProductName, int Quantity, Guid CompositionVersionId, int CompositionVersion,
    IReadOnlyList<AssemblyJobLine> Lines, string? DueDate) : ICommand<AssemblyJobEnvelope>;

internal sealed partial class RecordWasteValidator : AbstractValidator<RecordWasteCommand>
{
    public RecordWasteValidator()
    {
        RuleFor(x => x.InventoryItemId).NotEmpty().Must(v => Guid.TryParse(v, out _)).WithMessage("inventoryItemId deve ser um ID válido.");
        RuleFor(x => x.Quantity).NotNull().InclusiveBetween(0.001m, 100_000m);
        RuleFor(x => x.Reason).NotEmpty().Must(r => WasteReasons.All.Contains(r!)).WithMessage("reason deve ser um de: " + string.Join(", ", WasteReasons.All));
        RuleFor(x => x.Note).MaximumLength(300);
        RuleFor(x => x.IdempotencyKey).NotEmpty().Length(8, 120).Matches(KeyPattern()).WithMessage("Chave de idempotência inválida.");
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]+$")]
    private static partial Regex KeyPattern();
}

internal sealed class TransitionAssemblyJobValidator : AbstractValidator<TransitionAssemblyJobCommand>
{
    public TransitionAssemblyJobValidator()
    {
        RuleFor(x => x.TargetState).NotEmpty().Must(s => AssemblyStates.Operator.Contains(s!))
            .WithMessage("targetState deve ser um de: " + string.Join(", ", AssemblyStates.Operator));
        RuleFor(x => x.Reason).MaximumLength(300);
    }
}

internal sealed class ProductionCommandHandlers(IProductionRepository production, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<AllocateAssemblyJobCommand, AssemblyJobEnvelope>,
      ICommandHandler<ConsumeAssemblyJobCommand, ConsumeResult>,
      ICommandHandler<RecordWasteCommand, WasteEnvelope>,
      ICommandHandler<TransitionAssemblyJobCommand, AssemblyJobEnvelope>,
      ICommandHandler<PlanAssemblyJobCommand, AssemblyJobEnvelope>
{
    public async Task<Result<AssemblyJobEnvelope>> Handle(PlanAssemblyJobCommand request, CancellationToken cancellationToken)
    {
        var existing = await production.GetJobByOrderItemAsync(request.OrderId, request.OrderItemIndex, cancellationToken);
        if (existing is not null)
        {
            return new AssemblyJobEnvelope(AssemblyJobResponse.From(existing)); // replay do checkout devolve o existente
        }

        var planned = AssemblyJob.Plan(tenantContext.RequiredTenantId, request.OrderId, request.OrderItemIndex, request.VariantId, request.ProductName, request.Quantity,
            request.CompositionVersionId, request.CompositionVersion, request.Lines, request.DueDate, clock.GetUtcNow());
        if (planned.IsFailure)
        {
            return planned.Error;
        }

        production.Add(planned.Value);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            var raced = await production.GetJobByOrderItemAsync(request.OrderId, request.OrderItemIndex, cancellationToken);
            return raced is null ? Error.Conflict("CONFLICT", "Job de montagem já planejado.") : new AssemblyJobEnvelope(AssemblyJobResponse.From(raced));
        }

        return new AssemblyJobEnvelope(AssemblyJobResponse.From(planned.Value));
    }

    /// <summary>
    /// Separa o material da receita. O que não couber no saldo projetado bloqueia o job em vez de deixá-lo seguir:
    /// montar sem material é descobrir a falta na bancada, com o cliente esperando. Bloqueado volta à fila quando o
    /// material aparece: separar de novo tenta reservar de novo o que ficou de fora.
    /// </summary>
    public async Task<Result<AssemblyJobEnvelope>> Handle(AllocateAssemblyJobCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var job = await production.GetJobForUpdateAsync(request.Id, ct);
            if (job is null)
            {
                return Result.Failure<AssemblyJobEnvelope>(ProductionErrors.JobNotFound);
            }

            if (job.State is not (AssemblyStates.Planned or AssemblyStates.Blocked))
            {
                return Result.Failure<AssemblyJobEnvelope>(ProductionErrors.CannotAllocateAgain(job.State));
            }

            var now = clock.GetUtcNow();
            var existing = (await production.GetAllocationsAsync(job.Id, ct)).ToDictionary(a => a.IdempotencyKey);
            var missing = 0;
            var pending = new Dictionary<Guid, int>(); // reservas desta chamada ainda não gravadas (duas linhas do mesmo material)
            for (var index = 0; index < job.Lines.Count; index++)
            {
                var line = job.Lines[index];
                var key = $"assembly:{job.Id}:{index}";
                existing.TryGetValue(key, out var allocation);
                if (allocation is { IsHeld: true })
                {
                    continue; // já separado em tentativa anterior
                }

                var itemId = Guid.TryParse(line.InventoryItemId, out var parsed) ? parsed : Guid.Empty;
                var quantity = line.QuantityPerUnit * (1 + line.ExpectedWastePercent / 100) * job.Quantity;
                var needed = (int)Math.Ceiling(quantity);
                var available = await production.LockItemAndGetAvailableAsync(itemId, now, ct) - pending.GetValueOrDefault(itemId);
                var fits = available >= needed;
                if (fits)
                {
                    pending[itemId] = pending.GetValueOrDefault(itemId) + needed;
                }
                if (allocation is null)
                {
                    production.Add(new MaterialAllocation(job.TenantId, job.Id, itemId, quantity, fits, key, now));
                }
                else if (fits)
                {
                    allocation.Hold(now);
                }

                if (!fits && line.Required)
                {
                    missing++;
                }
            }

            var moved = missing > 0
                ? job.MoveTo(AssemblyStates.Blocked, $"sem material para {missing} insumo(s) obrigatório(s)", now)
                : job.MoveTo(AssemblyStates.Allocated, string.Empty, now);
            if (moved.IsFailure)
            {
                return Result.Failure<AssemblyJobEnvelope>(moved.Error);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new AssemblyJobEnvelope(AssemblyJobResponse.From(job)));
        }, cancellationToken);

    /// <summary>
    /// Consome o material separado: baixa lote por FEFO e registra o fato de consumo com o custo real. Tudo ou nada: se
    /// algum material não tem lote que cubra, nada é baixado. Reenviar não gasta duas vezes (a separação vira "consumed").
    /// </summary>
    public async Task<Result<ConsumeResult>> Handle(ConsumeAssemblyJobCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var job = await production.GetJobForUpdateAsync(request.Id, ct);
            if (job is null)
            {
                return Result.Failure<ConsumeResult>(ProductionErrors.JobNotFound);
            }

            if (job.State is not (AssemblyStates.Assembling or AssemblyStates.Ready))
            {
                return Result.Failure<ConsumeResult>(ProductionErrors.NotAssembling);
            }

            var now = clock.GetUtcNow();
            var consumed = 0;
            long totalCost = 0;
            foreach (var allocation in (await production.GetAllocationsAsync(job.Id, ct)).Where(a => a.IsHeld))
            {
                var withdrawal = await WithdrawAsync(allocation.InventoryItemId, allocation.ReservedQuantity, WithdrawalPurpose.Sale, now, ct);
                if (withdrawal.IsFailure)
                {
                    return Result.Failure<ConsumeResult>(withdrawal.Error);
                }

                var lineIndex = allocation.IdempotencyKey[(allocation.IdempotencyKey.LastIndexOf(':') + 1)..];
                production.Add(new MaterialConsumption(job.TenantId, job.Id, allocation.InventoryItemId, withdrawal.Value.Quantity, allocation.Quantity,
                    withdrawal.Value.TotalCostCents, $"assembly:{job.Id}:consume:{lineIndex}", now));
                allocation.MarkConsumed(now);
                consumed += withdrawal.Value.Quantity;
                totalCost += withdrawal.Value.TotalCostCents;
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new ConsumeResult(AssemblyJobResponse.From(job), consumed, totalCost));
        }, cancellationToken);

    /// <summary>Perda com causa estruturada. A baixa é real (FEFO, vencido sai primeiro) e o custo perdido fica registrado.</summary>
    public async Task<Result<WasteEnvelope>> Handle(RecordWasteCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var job = await production.GetJobAsync(request.JobId, ct);
            if (job is null)
            {
                return Result.Failure<WasteEnvelope>(ProductionErrors.JobNotFound);
            }

            var key = $"assembly:{job.Id}:waste:{request.IdempotencyKey}";
            if (await production.GetWasteByKeyAsync(key, ct) is { } replay)
            {
                return Result.Success(new WasteEnvelope(WasteRecordResponse.From(replay))); // reenvio não baixa de novo
            }

            var now = clock.GetUtcNow();
            var itemId = Guid.Parse(request.InventoryItemId!);
            var quantity = (int)Math.Ceiling(request.Quantity!.Value);
            var withdrawal = await WithdrawAsync(itemId, quantity, WithdrawalPurpose.Discard, now, ct);
            if (withdrawal.IsFailure)
            {
                return Result.Failure<WasteEnvelope>(withdrawal.Error);
            }

            var waste = new WasteRecord(job.TenantId, job.Id, itemId, withdrawal.Value.Quantity, request.Reason!, withdrawal.Value.TotalCostCents,
                request.Actor.UserId.ToString(), request.Note ?? string.Empty, key, now);
            production.Add(waste);
            try
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
            catch (UniqueConstraintViolationException)
            {
                return Result.Failure<WasteEnvelope>(Error.Conflict("CONFLICT", "Perda já registrada com esta chave de idempotência."));
            }

            return Result.Success(new WasteEnvelope(WasteRecordResponse.From(waste)));
        }, cancellationToken);

    public async Task<Result<AssemblyJobEnvelope>> Handle(TransitionAssemblyJobCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var job = await production.GetJobForUpdateAsync(request.Id, ct);
            if (job is null)
            {
                return Result.Failure<AssemblyJobEnvelope>(ProductionErrors.JobNotFound);
            }

            var now = clock.GetUtcNow();
            var moved = job.MoveTo(request.TargetState!, request.Reason ?? string.Empty, now);
            if (moved.IsFailure)
            {
                return Result.Failure<AssemblyJobEnvelope>(moved.Error);
            }

            // Job cancelado devolve o material separado para a próxima montagem.
            if (job.State == AssemblyStates.Cancelled)
            {
                foreach (var allocation in await production.GetAllocationsAsync(job.Id, ct))
                {
                    allocation.Release(now);
                }
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new AssemblyJobEnvelope(AssemblyJobResponse.From(job)));
        }, cancellationToken);

    private async Task<Result<MaterialWithdrawal>> WithdrawAsync(Guid itemId, int quantity, WithdrawalPurpose purpose, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lots = await production.GetLotsForWithdrawalAsync(itemId, cancellationToken);
        var plan = FefoAllocator.Plan(lots, quantity, purpose, now);
        if (!plan.IsSatisfied)
        {
            return ProductionErrors.LotsDoNotCover(quantity, plan.Shortfall);
        }

        InventoryLot.Apply(lots, plan);
        return new MaterialWithdrawal(quantity, plan.Allocations.Sum(a => (a.UnitCostCents ?? 0) * a.Quantity));
    }
}
