using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Ordering;
using Floruna.Domain.Fulfillments;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Logging;

namespace Floruna.Application.Fulfillments;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record FulfillmentLineResponse(string ProductId, string Name, int Quantity);

public sealed record FulfillmentPromiseResponse(string? Date, string? Window, string? ZoneName, long Fee);

public sealed record FulfillmentResponse(
    string Id, string OrderId, string Method, string State, int Version, IReadOnlyList<FulfillmentLineResponse> Lines, FulfillmentPromiseResponse? Promise,
    string? ScheduledFor, string? DispatchedAt, string? DeliveredAt, string FailureReason, string CreatedAt, string UpdatedAt)
{
    public static FulfillmentResponse From(Fulfillment f)
    {
        ArgumentNullException.ThrowIfNull(f);
        return new(f.Id.ToString(), f.OrderId.ToString(), f.Method, f.State, f.Version, [.. f.Lines.Select(l => new FulfillmentLineResponse(l.ProductId, l.Name, l.Quantity))],
            f.Promise is { } p ? new FulfillmentPromiseResponse(p.Date, p.Window, p.ZoneName, p.Fee) : null,
            Optional(f.ScheduledFor), Optional(f.DispatchedAt), Optional(f.DeliveredAt), f.FailureReason, CatalogMapping.Iso(f.CreatedAt), CatalogMapping.Iso(f.UpdatedAt));
    }

    private static string? Optional(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

public sealed record DeliveryTaskResponse(
    string Id, string FulfillmentId, string OrderId, string State, string Courier, string TrackingCode, int Attempts, string? LastAttemptAt, string FailureReason,
    string CreatedAt, string UpdatedAt)
{
    public static DeliveryTaskResponse From(DeliveryTask t)
    {
        ArgumentNullException.ThrowIfNull(t);
        return new(t.Id.ToString(), t.FulfillmentId.ToString(), t.OrderId.ToString(), t.State, t.Courier, t.TrackingCode, t.Attempts,
            t.LastAttemptAt is { } at ? CatalogMapping.Iso(at) : null, t.FailureReason, CatalogMapping.Iso(t.CreatedAt), CatalogMapping.Iso(t.UpdatedAt));
    }
}

public sealed record FulfillmentList(IReadOnlyList<FulfillmentResponse> Fulfillments);

public sealed record FulfillmentReport(FulfillmentResponse Fulfillment, IReadOnlyList<DeliveryTaskResponse> DeliveryTasks);

public sealed record FulfillmentEnvelope(FulfillmentResponse Fulfillment);

// ── Consultas ──

public sealed record ListFulfillmentsQuery(string? State) : IQuery<FulfillmentList>;

public sealed record GetFulfillmentQuery(Guid Id) : IQuery<FulfillmentReport>;

internal sealed class ListFulfillmentsValidator : AbstractValidator<ListFulfillmentsQuery>
{
    public ListFulfillmentsValidator() =>
        RuleFor(x => x.State).Must(s => s is null || FulfillmentStates.All.Contains(s)).WithMessage("state deve ser um de: " + string.Join(", ", FulfillmentStates.All));
}

internal sealed class FulfillmentQueryHandlers(IFulfillmentRepository repository)
    : IQueryHandler<ListFulfillmentsQuery, FulfillmentList>,
      IQueryHandler<GetFulfillmentQuery, FulfillmentReport>
{
    /// <summary>Mesmo teto de listas de configuração do Nest.</summary>
    private const int ListLimit = 200;

    public async Task<Result<FulfillmentList>> Handle(ListFulfillmentsQuery request, CancellationToken cancellationToken) =>
        new FulfillmentList([.. (await repository.ListAsync(request.State, ListLimit, cancellationToken)).Select(FulfillmentResponse.From)]);

    public async Task<Result<FulfillmentReport>> Handle(GetFulfillmentQuery request, CancellationToken cancellationToken)
    {
        var fulfillment = await repository.GetAsync(request.Id, cancellationToken);
        if (fulfillment is null)
        {
            return FulfillmentErrors.NotFound;
        }

        var tasks = await repository.ListTasksAsync(request.Id, cancellationToken);
        return new FulfillmentReport(FulfillmentResponse.From(fulfillment), [.. tasks.Select(DeliveryTaskResponse.From)]);
    }
}

// ── Comandos ──

/// <summary><c>PATCH /fulfillments/:id/state</c>: agendar, despachar, entregar ou registrar falha. Reenvio da mesma chave não repete efeito.</summary>
public sealed record TransitionFulfillmentCommand(
    Guid Id, string? TargetState, string? ExpectedState, string? IdempotencyKey, string? Reason, string? Courier, string? TrackingCode, Guid ActorId, string ActorRole)
    : ICommand<FulfillmentEnvelope>;

internal sealed partial class TransitionFulfillmentValidator : AbstractValidator<TransitionFulfillmentCommand>
{
    public TransitionFulfillmentValidator()
    {
        var states = string.Join(", ", FulfillmentStates.All);
        RuleFor(x => x.TargetState).NotNull().Must(s => s is not null && FulfillmentStates.All.Contains(s)).WithMessage("targetState deve ser um de: " + states);
        RuleFor(x => x.ExpectedState).Must(s => s is null || FulfillmentStates.All.Contains(s)).WithMessage("expectedState deve ser um de: " + states);
        RuleFor(x => x.IdempotencyKey).NotNull().MinimumLength(8).MaximumLength(120).Matches(SafeKey()).WithMessage("Chave de idempotência inválida.");
        RuleFor(x => x.Reason).MaximumLength(300);
        RuleFor(x => x.Courier).MaximumLength(120);
        RuleFor(x => x.TrackingCode).MaximumLength(60).Matches(SafeKey()).When(x => x.TrackingCode is not null).WithMessage("Código de rastreio inválido.");
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]+$")]
    private static partial Regex SafeKey();
}

/// <summary>
/// Ponte entre execução e venda enquanto o pedido segue como leitura oficial. As duas projeções são idempotentes e
/// sem volta: quem move a execução projeta no pedido e não reprojeta; quem move o pedido sincroniza a execução e para por ali.
/// </summary>
internal sealed class TransitionFulfillmentHandler(
    IFulfillmentRepository repository, IUnitOfWork unitOfWork, ISender sender, TimeProvider clock, ILogger<TransitionFulfillmentHandler> logger)
    : ICommandHandler<TransitionFulfillmentCommand, FulfillmentEnvelope>
{
    public async Task<Result<FulfillmentEnvelope>> Handle(TransitionFulfillmentCommand request, CancellationToken cancellationToken)
    {
        var moved = await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var fulfillment = await repository.GetForUpdateAsync(request.Id, ct);
            if (fulfillment is null)
            {
                return Result.Failure<Fulfillment>(FulfillmentErrors.NotFound);
            }

            // Reenvio da mesma chave devolve o estado já alcançado, sem repetir efeito.
            if (await repository.TransitionRecordedAsync(fulfillment.Id, request.IdempotencyKey!, ct))
            {
                return Result.Success(fulfillment);
            }

            var command = new FulfillmentCommand(
                request.TargetState!, request.ExpectedState, request.IdempotencyKey!, request.Reason, request.Courier, request.TrackingCode,
                "user", request.ActorId.ToString(), request.ActorRole);
            var openTask = await repository.GetOpenTaskAsync(fulfillment.Id, ct);
            var move = fulfillment.Transition(command, openTask, clock.GetUtcNow());
            if (move.IsFailure)
            {
                return Result.Failure<Fulfillment>(move.Error);
            }

            repository.Add(move.Value.Transition);
            if (move.Value.NewTask is { } task)
            {
                repository.Add(task);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(fulfillment);
        }, cancellationToken);
        if (moved.IsFailure)
        {
            return moved.Error;
        }

        var fulfillmentState = moved.Value;
        if (FulfillmentStates.ToOrderStatus(request.TargetState!) is { } orderStatus)
        {
            await ProjectOnOrderAsync(fulfillmentState.OrderId, orderStatus, request, cancellationToken);
        }

        return new FulfillmentEnvelope(FulfillmentResponse.From(fulfillmentState));
    }

    /// <summary>
    /// Projeta no pedido sem <c>expectedState</c>: quem manda na ordem é a execução, e o comando explícito exigiria conhecer
    /// o estado atual da venda. O pedido pode já estar adiante (outro operador); a execução é fato e não volta atrás
    /// só porque a projeção não coube.
    /// </summary>
    private async Task ProjectOnOrderAsync(Guid orderId, string orderStatus, TransitionFulfillmentCommand request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await sender.Send(new ChangeOrderStatusCommand(orderId, orderStatus, null, null, null, request.ActorId, request.ActorRole), cancellationToken);
            if (result.IsFailure)
            {
                logger.LogWarning("Execução do pedido {OrderId}: projeção para \"{Status}\" recusada: {Reason}", orderId, orderStatus, result.Error.Message);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Execução do pedido {OrderId}: projeção para \"{Status}\" falhou.", orderId, orderStatus);
        }
    }
}

/// <summary>
/// Gancho do checkout: a execução nasce com o pedido (uma por pedido; reenvio devolve a existente). O checkout ainda
/// não chama este comando: quem porta <c>orders</c> liga aqui.
/// </summary>
public sealed record EnsureFulfillmentForOrderCommand(Guid OrderId, string Method, IReadOnlyList<FulfillmentLine> Lines, FulfillmentPromise? Promise) : ICommand<FulfillmentEnvelope>;

internal sealed class EnsureFulfillmentForOrderHandler(IFulfillmentRepository repository, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : ICommandHandler<EnsureFulfillmentForOrderCommand, FulfillmentEnvelope>
{
    public async Task<Result<FulfillmentEnvelope>> Handle(EnsureFulfillmentForOrderCommand request, CancellationToken cancellationToken)
    {
        if (!FulfillmentMethods.All.Contains(request.Method))
        {
            return Error.Validation("VALIDATION_ERROR", "Método de execução inválido.");
        }

        var existing = await repository.GetByOrderAsync(request.OrderId, cancellationToken);
        if (existing is not null)
        {
            return new FulfillmentEnvelope(FulfillmentResponse.From(existing));
        }

        var fulfillment = Fulfillment.CreateForOrder(tenantContext.RequiredTenantId, request.OrderId, request.Method, request.Lines, request.Promise, clock.GetUtcNow());
        repository.Add(fulfillment);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new FulfillmentEnvelope(FulfillmentResponse.From(fulfillment));
    }
}

/// <summary>
/// Gancho do status do pedido: mantém a execução em sincronia quando o operador move o PEDIDO. Não projeta de volta e
/// nunca derruba a venda (execução divergente é problema menor do que pedido que não avança). Devolve quando a
/// execução se moveu. Quem porta <c>orders</c> chama depois de mudar o status.
/// </summary>
public sealed record SyncFulfillmentWithOrderStatusCommand(Guid OrderId, string OrderStatus) : ICommand<bool>;

internal sealed class SyncFulfillmentWithOrderStatusHandler(
    IFulfillmentRepository repository, IUnitOfWork unitOfWork, TimeProvider clock, ILogger<SyncFulfillmentWithOrderStatusHandler> logger)
    : ICommandHandler<SyncFulfillmentWithOrderStatusCommand, bool>
{
    public async Task<Result<bool>> Handle(SyncFulfillmentWithOrderStatusCommand request, CancellationToken cancellationToken)
    {
        var target = FulfillmentStates.FromOrderStatus(request.OrderStatus);
        if (target is null)
        {
            return false;
        }

        try
        {
            return await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                var current = await repository.GetByOrderAsync(request.OrderId, ct);
                if (current is null || current.State == target || (target == FulfillmentStates.OutForDelivery && current.Method != FulfillmentMethods.Delivery))
                {
                    return Result.Success(false);
                }

                var fulfillment = await repository.GetForUpdateAsync(current.Id, ct);
                var key = $"order-status:{request.OrderId}:{request.OrderStatus}";
                if (fulfillment is null || await repository.TransitionRecordedAsync(fulfillment.Id, key, ct))
                {
                    return Result.Success(false);
                }

                var command = new FulfillmentCommand(target, null, key, $"order_{request.OrderStatus}", null, null, "system", string.Empty, string.Empty);
                var move = fulfillment.Transition(command, await repository.GetOpenTaskAsync(fulfillment.Id, ct), clock.GetUtcNow());
                if (move.IsFailure)
                {
                    logger.LogWarning("Pedido {OrderId}: execução não acompanhou \"{Status}\": {Reason}", request.OrderId, request.OrderStatus, move.Error.Message);
                    return Result.Success(false);
                }

                repository.Add(move.Value.Transition);
                if (move.Value.NewTask is { } task)
                {
                    repository.Add(task);
                }

                await unitOfWork.SaveChangesAsync(ct);
                return Result.Success(true);
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Pedido {OrderId}: execução não acompanhou \"{Status}\".", request.OrderId, request.OrderStatus);
            return false;
        }
    }
}
