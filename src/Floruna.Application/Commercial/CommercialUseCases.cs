using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Finance;
using Floruna.Application.Messaging;
using Floruna.Domain.Commercial;
using Floruna.Domain.Finance;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Commercial;

// ── Contrato (formato do Nest) ──

public sealed record SubscriptionPlanResponse(
    string Id, string Name, string Description, long Price, string Frequency, IReadOnlyList<string> ProductIds, bool Active, string CreatedAt, string UpdatedAt)
{
    public static SubscriptionPlanResponse From(FlowerSubscriptionPlan p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.Name, p.Description, p.Price, p.Frequency, p.ProductIds, p.Active, CatalogMapping.Iso(p.CreatedAt), CatalogMapping.Iso(p.UpdatedAt));
    }
}

public sealed record SubscriptionResponse(
    string Id, string PlanId, string CustomerName, string CustomerEmail, string CustomerPhone, string DeliveryAddress, string Status,
    string? NextDeliveryAt, long PriceCents, string? StartedAt, string? CanceledAt, string? PausedAt, string? LastCycleAt, int CyclesCount,
    string CreatedAt, string UpdatedAt)
{
    public static SubscriptionResponse From(FlowerSubscription s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id.ToString(), s.PlanId.ToString(), s.CustomerName, s.CustomerEmail, s.CustomerPhone, s.DeliveryAddress, s.Status,
            Iso(s.NextDeliveryAt), s.PriceCents, Iso(s.StartedAt), Iso(s.CanceledAt), Iso(s.PausedAt), Iso(s.LastCycleAt), s.CyclesCount,
            CatalogMapping.Iso(s.CreatedAt), CatalogMapping.Iso(s.UpdatedAt));
    }

    private static string? Iso(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

public sealed record ProposalResponse(
    string Id, string Title, string CustomerName, string CustomerEmail, string CustomerPhone, string EventDate, string Venue,
    IReadOnlyList<ProposalItem> Items, long Discount, string Status, string Notes, string CreatedAt, string UpdatedAt)
{
    public static ProposalResponse From(EventProposal p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.Title, p.CustomerName, p.CustomerEmail, p.CustomerPhone, CatalogMapping.Iso(p.EventDate), p.Venue, p.Items, p.Discount,
            p.Status, p.Notes, CatalogMapping.Iso(p.CreatedAt), CatalogMapping.Iso(p.UpdatedAt));
    }
}

public sealed record CommercialOverview(IReadOnlyList<SubscriptionPlanResponse> Plans, IReadOnlyList<SubscriptionResponse> Subscriptions, IReadOnlyList<ProposalResponse> Proposals);

public sealed record ClubMetrics(long ActiveSubscribers, long MrrCents, double ChurnRate, double AverageCycles);

public interface ICommercialRepository
{
    void Add(FlowerSubscriptionPlan plan);

    void Add(FlowerSubscription subscription);

    void Add(EventProposal proposal);

    Task<FlowerSubscriptionPlan?> GetPlanAsync(Guid id, CancellationToken cancellationToken);

    Task<FlowerSubscription?> GetSubscriptionAsync(Guid id, CancellationToken cancellationToken);

    Task<EventProposal?> GetProposalAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<FlowerSubscriptionPlan>> PlansAsync(bool activeOnly, CancellationToken cancellationToken);

    Task<IReadOnlyList<FlowerSubscription>> SubscriptionsAsync(string? status, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<EventProposal>> ProposalsAsync(int limit, CancellationToken cancellationToken);

    Task<long> CanceledSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);
}

// ── Mensagens ──

public sealed record ListPublicPlansQuery : IQuery<IReadOnlyList<SubscriptionPlanResponse>>;

public sealed record SubscribeCommand(string? PlanId, string? CustomerName, string? CustomerEmail, string? CustomerPhone, string? DeliveryAddress) : ICommand<SubscriptionResponse>;

public sealed record GetCommercialOverviewQuery : IQuery<CommercialOverview>;

public sealed record CreateSubscriptionPlanCommand(string? Name, string? Description, long Price, string? Frequency, IReadOnlyList<string>? ProductIds, bool? Active)
    : ICommand<SubscriptionPlanResponse>;

public sealed record ProposalItemInput(string? Description, int Quantity, long UnitPrice, long FrozenUnitCost);

public sealed record CreateProposalCommand(
    string? Title, string? CustomerName, string? CustomerEmail, string? CustomerPhone, string? EventDate, string? Venue,
    IReadOnlyList<ProposalItemInput>? Items, long? Discount, string? Notes) : ICommand<ProposalResponse>;

public sealed record SetSubscriptionStatusCommand(Guid SubscriptionId, string Status) : ICommand<SubscriptionResponse>;

public sealed record SetProposalStatusCommand(Guid ProposalId, string Status) : ICommand<ProposalResponse>;

public sealed record GetClubMetricsQuery : IQuery<ClubMetrics>;

internal sealed class SubscribeValidator : AbstractValidator<SubscribeCommand>
{
    public SubscribeValidator()
    {
        RuleFor(x => x.PlanId).NotEmpty();
        RuleFor(x => x.CustomerName).NotEmpty().MaximumLength(120);
        RuleFor(x => x.CustomerEmail).NotEmpty().EmailAddress().MaximumLength(254);
        RuleFor(x => x.CustomerPhone).NotEmpty().MaximumLength(40);
        RuleFor(x => x.DeliveryAddress).MaximumLength(300);
    }
}

internal sealed class CreateSubscriptionPlanValidator : AbstractValidator<CreateSubscriptionPlanCommand>
{
    public CreateSubscriptionPlanValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Description).MaximumLength(1000);
        RuleFor(x => x.Price).GreaterThanOrEqualTo(1);
        RuleFor(x => x.Frequency).Must(f => f is not null && SubscriptionFrequency.CycleDays.ContainsKey(f)).WithMessage("frequency deve ser weekly, biweekly ou monthly.");
        RuleFor(x => x.ProductIds).Must(p => p is null || p.Count <= 50).WithMessage("Até 50 produtos por plano.");
    }
}

internal sealed class CreateProposalValidator : AbstractValidator<CreateProposalCommand>
{
    public CreateProposalValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.CustomerName).NotEmpty().MaximumLength(120);
        RuleFor(x => x.CustomerEmail).NotEmpty().EmailAddress().MaximumLength(254);
        RuleFor(x => x.CustomerPhone).MaximumLength(40);
        RuleFor(x => x.EventDate).Must(FinanceDates.IsValid).WithMessage("eventDate deve ser uma data ISO 8601.");
        RuleFor(x => x.Venue).MaximumLength(300);
        RuleFor(x => x.Items).NotNull().Must(i => i is null || i.Count <= 100).WithMessage("Até 100 itens.");
        RuleForEach(x => x.Items).ChildRules(i =>
        {
            i.RuleFor(x => x.Description).NotEmpty().MaximumLength(300);
            i.RuleFor(x => x.Quantity).InclusiveBetween(1, 100_000);
            i.RuleFor(x => x.UnitPrice).GreaterThanOrEqualTo(0);
            i.RuleFor(x => x.FrozenUnitCost).GreaterThanOrEqualTo(0);
        });
        RuleFor(x => x.Discount).GreaterThanOrEqualTo(0).When(x => x.Discount is not null);
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

// ── Handlers ──

internal sealed class CommercialHandlers(
    ICommercialRepository repository, IFinanceRepository finance, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : IQueryHandler<ListPublicPlansQuery, IReadOnlyList<SubscriptionPlanResponse>>,
      ICommandHandler<SubscribeCommand, SubscriptionResponse>,
      IQueryHandler<GetCommercialOverviewQuery, CommercialOverview>,
      ICommandHandler<CreateSubscriptionPlanCommand, SubscriptionPlanResponse>,
      ICommandHandler<CreateProposalCommand, ProposalResponse>,
      ICommandHandler<SetSubscriptionStatusCommand, SubscriptionResponse>,
      ICommandHandler<SetProposalStatusCommand, ProposalResponse>,
      IQueryHandler<GetClubMetricsQuery, ClubMetrics>
{
    public async Task<Result<IReadOnlyList<SubscriptionPlanResponse>>> Handle(ListPublicPlansQuery request, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<SubscriptionPlanResponse>>([.. (await repository.PlansAsync(activeOnly: true, cancellationToken))
            .OrderBy(p => p.Price).Select(SubscriptionPlanResponse.From)]);

    public async Task<Result<SubscriptionResponse>> Handle(SubscribeCommand request, CancellationToken cancellationToken)
    {
        var plan = Guid.TryParse(request.PlanId, out var planId) ? await repository.GetPlanAsync(planId, cancellationToken) : null;
        if (plan is null)
        {
            return Error.Validation("VALIDATION_ERROR", "Plano de assinatura indisponível.");
        }

        var subscription = FlowerSubscription.Subscribe(tenantContext.RequiredTenantId, plan, request.CustomerName!, request.CustomerEmail!,
            request.CustomerPhone!, request.DeliveryAddress ?? string.Empty, clock.GetUtcNow());
        if (subscription.IsFailure)
        {
            return subscription.Error;
        }

        repository.Add(subscription.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return SubscriptionResponse.From(subscription.Value);
    }

    public async Task<Result<CommercialOverview>> Handle(GetCommercialOverviewQuery request, CancellationToken cancellationToken) =>
        new CommercialOverview(
            [.. (await repository.PlansAsync(activeOnly: false, cancellationToken)).OrderByDescending(p => p.CreatedAt).Select(SubscriptionPlanResponse.From)],
            [.. (await repository.SubscriptionsAsync(null, 200, cancellationToken)).Select(SubscriptionResponse.From)],
            [.. (await repository.ProposalsAsync(200, cancellationToken)).Select(ProposalResponse.From)]);

    public async Task<Result<SubscriptionPlanResponse>> Handle(CreateSubscriptionPlanCommand request, CancellationToken cancellationToken)
    {
        var plan = FlowerSubscriptionPlan.Create(tenantContext.RequiredTenantId, request.Name!, request.Description ?? string.Empty, request.Price,
            request.Frequency!, request.ProductIds ?? [], request.Active ?? true, clock.GetUtcNow());
        if (plan.IsFailure)
        {
            return plan.Error;
        }

        repository.Add(plan.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return SubscriptionPlanResponse.From(plan.Value);
    }

    public async Task<Result<ProposalResponse>> Handle(CreateProposalCommand request, CancellationToken cancellationToken)
    {
        var proposal = EventProposal.Create(tenantContext.RequiredTenantId, new EventProposalData(
            request.Title!, request.CustomerName!, request.CustomerEmail!, request.CustomerPhone ?? string.Empty,
            FinanceDates.ParseOptional(request.EventDate)!.Value, request.Venue ?? string.Empty,
            [.. request.Items!.Select(i => new ProposalItem(i.Description!, i.Quantity, i.UnitPrice, i.FrozenUnitCost))],
            request.Discount ?? 0, request.Notes ?? string.Empty), clock.GetUtcNow());
        repository.Add(proposal);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return ProposalResponse.From(proposal);
    }

    public async Task<Result<SubscriptionResponse>> Handle(SetSubscriptionStatusCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await finance.EnsureDefaultsAsync(now, cancellationToken);
        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var subscription = await repository.GetSubscriptionAsync(request.SubscriptionId, ct);
            if (subscription is null)
            {
                return Result.Failure<SubscriptionResponse>(Error.NotFound("NOT_FOUND", "Assinatura não encontrada."));
            }

            var firstActivation = subscription.SetStatus(request.Status, now);
            if (firstActivation.IsFailure)
            {
                return Result.Failure<SubscriptionResponse>(firstActivation.Error);
            }

            if (firstActivation.Value && await repository.GetPlanAsync(subscription.PlanId, ct) is { } plan)
            {
                // Primeiro ciclo: recebível da competência mensal (idempotente pela chave da origem).
                var competence = now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                var receivable = await ReceivableAsync(
                    $"receivable:subscription:{subscription.Id}:{competence}", "subscriptions", $"{plan.Name} · {competence}", subscription.CustomerName,
                    subscription.NextDeliveryAt ?? now, subscription.PriceCents, "subscription", subscription.Id, now, ct);
                if (receivable.IsFailure)
                {
                    return Result.Failure<SubscriptionResponse>(receivable.Error);
                }
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(SubscriptionResponse.From(subscription));
        }, cancellationToken);
    }

    public async Task<Result<ProposalResponse>> Handle(SetProposalStatusCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await finance.EnsureDefaultsAsync(now, cancellationToken);
        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var proposal = await repository.GetProposalAsync(request.ProposalId, ct);
            if (proposal is null)
            {
                return Result.Failure<ProposalResponse>(Error.NotFound("NOT_FOUND", "Proposta não encontrada."));
            }

            var changed = proposal.SetStatus(request.Status, now);
            if (changed.IsFailure)
            {
                return Result.Failure<ProposalResponse>(changed.Error);
            }

            // Aprovada: a proposta vira conta a receber, com vencimento na data do evento (uma vez só).
            if (request.Status == "approved" && proposal.Total >= 1)
            {
                var receivable = await ReceivableAsync(
                    $"receivable:proposal:{proposal.Id}:installment:1", "events", proposal.Title, proposal.CustomerName, proposal.EventDate,
                    proposal.Total, "proposal", proposal.Id, now, ct);
                if (receivable.IsFailure)
                {
                    return Result.Failure<ProposalResponse>(receivable.Error);
                }
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(ProposalResponse.From(proposal));
        }, cancellationToken);
    }

    public async Task<Result<ClubMetrics>> Handle(GetClubMetricsQuery request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var plans = (await repository.PlansAsync(activeOnly: false, cancellationToken)).ToDictionary(p => p.Id);
        var active = await repository.SubscriptionsAsync(FlowerSubscriptionStatus.Active, int.MaxValue, cancellationToken);
        long mrr = 0, cycles = 0;
        foreach (var subscription in active)
        {
            var plan = plans.GetValueOrDefault(subscription.PlanId);
            var price = subscription.PriceCents > 0 ? subscription.PriceCents : plan?.Price ?? 0;
            var days = SubscriptionFrequency.CycleDays.GetValueOrDefault(plan?.Frequency ?? "monthly", 30);
            mrr += (long)Math.Round(price * 30d / days, MidpointRounding.AwayFromZero);
            cycles += subscription.CyclesCount;
        }

        var churned = await repository.CanceledSinceAsync(now.AddDays(-30), cancellationToken);
        var baseAtStart = active.Count + churned;
        return new ClubMetrics(
            active.Count, mrr,
            baseAtStart > 0 ? Math.Round((double)churned / baseAtStart, 4, MidpointRounding.AwayFromZero) : 0,
            active.Count > 0 ? Math.Round((double)cycles / active.Count, 2, MidpointRounding.AwayFromZero) : 0);
    }

    private async Task<Result> ReceivableAsync(
        string sourceKey, string categoryKey, string description, string customerName, DateTimeOffset dueDate, long amount, string originType, Guid originId,
        DateTimeOffset now, CancellationToken ct)
    {
        if (await finance.FindEntryBySourceKeyAsync(sourceKey, ct) is not null)
        {
            return Result.Success();
        }

        var entry = FinancialEntry.Create(tenantContext.RequiredTenantId, new FinancialEntryDraft(
            FinanceDirection.Receivable, description, "customer", string.Empty, customerName, await finance.CategoryIdBySystemKeyAsync(categoryKey, ct),
            dueDate, now, amount, string.Empty), new FinancialOrigin(originType, originId.ToString(), 1, sourceKey), "sistema", now);
        if (entry.IsFailure)
        {
            return entry.Error;
        }

        finance.Add(entry.Value);
        return Result.Success();
    }
}
