using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Domain.Audit;
using Floruna.Domain.Ordering;
using Floruna.Domain.Settings;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Ordering;

/// <summary>Política de aprovação do buquê lida das configurações da loja (padrão: desligada, 10 min, seguir no silêncio).</summary>
public sealed class BouquetPolicyReader(IStoreSettingsRepository settings)
{
    public async Task<BouquetApprovalPolicy> ReadAsync(CancellationToken cancellationToken) =>
        await settings.GetAsync(cancellationToken) is { } s
            ? BouquetApprovalPolicy.From(s.BouquetApprovalEnabled, s.BouquetApprovalWindowMinutes, s.BouquetApprovalOnTimeout)
            : BouquetApprovalPolicy.Disabled;
}

/// <summary><c>POST /orders/:id/bouquet-previews</c>: a loja envia a foto do buquê pronto e abre o prazo (uma rodada anterior sem resposta é substituída).</summary>
public sealed record SendBouquetPreviewCommand(Guid OrderId, string? PhotoUrl, string? Note, AuditActor Actor, string ActorEmail) : ICommand<OrderEnvelope>;

/// <summary><c>POST /orders/:id/bouquet-previews/release</c>: a loja libera o envio sem esperar o comprador.</summary>
public sealed record ReleaseBouquetCommand(Guid OrderId, AuditActor Actor, string ActorEmail) : ICommand<OrderEnvelope>;

/// <summary><c>POST /orders/:id/bouquet-previews/decision</c>: o comprador (token do acompanhamento) aprova ou pede ajuste.</summary>
public sealed record DecideBouquetPreviewCommand(Guid OrderId, string? Token, bool? Approve, string? Comment) : ICommand<OrderEnvelope>;

/// <summary>Varredura: grava o vencimento da rodada aberta. Devolve se algo venceu.</summary>
public sealed record ExpireBouquetPreviewCommand(Guid OrderId) : ICommand<bool>;

internal sealed partial class SendBouquetPreviewValidator : AbstractValidator<SendBouquetPreviewCommand>
{
    public SendBouquetPreviewValidator()
    {
        // Caminho do próprio upload (/uploads/...) ou URL http(s). "//host" fica de fora: é outra origem disfarçada de caminho.
        RuleFor(x => x.PhotoUrl).NotNull().MaximumLength(2048).Matches(PhotoUrl()).WithMessage("URL da foto inválida.");
        RuleFor(x => x.Note).MaximumLength(500);
    }

    [GeneratedRegex(@"^(https?://\S+|/(?!/)\S*)$")]
    private static partial Regex PhotoUrl();
}

internal sealed class DecideBouquetPreviewValidator : AbstractValidator<DecideBouquetPreviewCommand>
{
    public DecideBouquetPreviewValidator()
    {
        RuleFor(x => x.Token).NotNull().Length(8, 200);
        RuleFor(x => x.Approve).NotNull().WithMessage("approve deve ser booleano.");
        RuleFor(x => x.Comment).MaximumLength(1000);
    }
}

internal sealed class BouquetApprovalHandlers(
    IOrderRepository orders,
    BouquetPolicyReader policies,
    IAuditRepository audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock)
    : ICommandHandler<SendBouquetPreviewCommand, OrderEnvelope>,
      ICommandHandler<ReleaseBouquetCommand, OrderEnvelope>,
      ICommandHandler<DecideBouquetPreviewCommand, OrderEnvelope>,
      ICommandHandler<ExpireBouquetPreviewCommand, bool>
{
    public async Task<Result<OrderEnvelope>> Handle(SendBouquetPreviewCommand request, CancellationToken cancellationToken)
    {
        var policy = await policies.ReadAsync(cancellationToken);
        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetForUpdateAsync(new OrderId(request.OrderId), ct);
            if (order is null)
            {
                return Result.Failure<OrderEnvelope>(OrderErrors.NotFound);
            }

            var now = clock.GetUtcNow();
            var sent = order.SendBouquetPreview(request.PhotoUrl!, request.Note, policy, request.ActorEmail, now);
            if (sent.IsFailure)
            {
                return Result.Failure<OrderEnvelope>(sent.Error);
            }

            audit.Add(AuditEntry.Record(order.TenantId, "order.bouquet_preview", request.Actor, "order", order.Id.ToString(),
                $"Foto do buquê enviada para {order.Customer.Name} (prazo de {policy.WindowMinutes} min).", now));
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new OrderEnvelope(OrderResponse.From(order, internalView: true)));
        }, cancellationToken);
    }

    public async Task<Result<OrderEnvelope>> Handle(ReleaseBouquetCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetForUpdateAsync(new OrderId(request.OrderId), ct);
            if (order is null)
            {
                return Result.Failure<OrderEnvelope>(OrderErrors.NotFound);
            }

            var now = clock.GetUtcNow();
            var released = order.ReleaseBouquet(request.ActorEmail, now);
            if (released.IsFailure)
            {
                return Result.Failure<OrderEnvelope>(released.Error);
            }

            audit.Add(AuditEntry.Record(order.TenantId, "order.bouquet_preview", request.Actor, "order", order.Id.ToString(),
                $"Envio liberado sem aprovação do cliente ({order.Customer.Name}).", now));
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new OrderEnvelope(OrderResponse.From(order, internalView: true)));
        }, cancellationToken);

    public async Task<Result<OrderEnvelope>> Handle(DecideBouquetPreviewCommand request, CancellationToken cancellationToken)
    {
        Error? afterCommit = null;
        var decided = await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetForUpdateAsync(new OrderId(request.OrderId), ct);
            // "Não existe" e "token errado" respondem igual: não revela quais pedidos existem.
            if (order is null || !order.CanBeReadWith(request.Token))
            {
                return Result.Failure<Order>(OrderErrors.NotFound);
            }

            var result = order.DecideBouquetPreview(request.Approve ?? false, request.Comment, clock.GetUtcNow(), out var expiredNow);
            if (result.IsFailure && !expiredNow)
            {
                return Result.Failure<Order>(result.Error);
            }

            afterCommit = result.IsFailure ? result.Error : null; // vencida: grava o vencimento e devolve o erro depois do commit
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(order);
        }, cancellationToken);
        if (afterCommit is not null)
        {
            return afterCommit;
        }

        return decided.IsFailure ? decided.Error : new OrderEnvelope(OrderResponse.From(decided.Value, internalView: false));
    }

    public async Task<Result<bool>> Handle(ExpireBouquetPreviewCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetForUpdateAsync(new OrderId(request.OrderId), ct);
            var expired = order?.ExpireBouquetPreview(clock.GetUtcNow()) ?? false;
            if (expired)
            {
                await unitOfWork.SaveChangesAsync(ct);
            }

            return Result.Success(expired);
        }, cancellationToken);
}
