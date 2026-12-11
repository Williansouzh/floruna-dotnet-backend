using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Crm;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Crm;

public sealed record CrmContact(string Email, string Name, string Phone, long Orders, long LifetimeValue, string LastOrderAt);

public sealed record CustomerReminderResponse(
    string Id, string CustomerEmail, string CustomerName, string CustomerPhone, string Occasion, string NextDate, bool Yearly, string Notes,
    bool Active, string CreatedAt, string UpdatedAt)
{
    public static CustomerReminderResponse From(CustomerReminder r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new(r.Id.ToString(), r.CustomerEmail, r.CustomerName, r.CustomerPhone, r.Occasion, CatalogMapping.Iso(r.NextDate), r.Yearly, r.Notes,
            r.Active, CatalogMapping.Iso(r.CreatedAt), CatalogMapping.Iso(r.UpdatedAt));
    }
}

public sealed record CrmDashboard(IReadOnlyList<CrmContact> Contacts, IReadOnlyList<CustomerReminderResponse> Reminders);

/// <summary>Pedido pago reduzido ao que a carteira de clientes soma.</summary>
public sealed record CrmOrderFact(string Email, string Name, string Phone, long Total, DateTimeOffset CreatedAt);

public interface ICrmRepository
{
    void Add(CustomerReminder reminder);

    Task<CustomerReminder?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Pedidos com pagamento aprovado e e-mail informado.</summary>
    Task<IReadOnlyList<CrmOrderFact>> PaidOrdersWithEmailAsync(CancellationToken cancellationToken);

    /// <summary>Lembretes ativos, do mais próximo ao mais distante (até 100).</summary>
    Task<IReadOnlyList<CustomerReminder>> ActiveRemindersAsync(CancellationToken cancellationToken);
}

public sealed record GetCrmDashboardQuery : IQuery<CrmDashboard>;

public sealed record CreateReminderCommand(
    string? CustomerEmail, string? CustomerName, string? CustomerPhone, string? Occasion, string? NextDate, bool? Yearly, string? Notes)
    : ICommand<CustomerReminderResponse>;

public sealed record CompleteReminderCommand(Guid ReminderId) : ICommand<CustomerReminderResponse>;

internal sealed class CreateReminderValidator : AbstractValidator<CreateReminderCommand>
{
    public CreateReminderValidator()
    {
        RuleFor(x => x.CustomerEmail).NotEmpty().EmailAddress();
        RuleFor(x => x.CustomerName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.CustomerPhone).MaximumLength(30);
        RuleFor(x => x.Occasion).Must(o => o is not null && CustomerReminder.Occasions.Contains(o))
            .WithMessage("occasion deve ser um de: aniversario, casamento, namoro, maes, outra");
        RuleFor(x => x.NextDate).Must(d => Finance.FinanceDates.IsValid(d)).WithMessage("nextDate deve ser uma data ISO 8601.");
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

internal sealed class CrmHandlers(ICrmRepository repository, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : IQueryHandler<GetCrmDashboardQuery, CrmDashboard>,
      ICommandHandler<CreateReminderCommand, CustomerReminderResponse>,
      ICommandHandler<CompleteReminderCommand, CustomerReminderResponse>
{
    public async Task<Result<CrmDashboard>> Handle(GetCrmDashboardQuery request, CancellationToken cancellationToken)
    {
        var orders = await repository.PaidOrdersWithEmailAsync(cancellationToken);
        // Carteira: um contato por e-mail (sem diferenciar maiúsculas), com o nome/telefone do pedido mais recente.
        var contacts = orders
            .GroupBy(o => o.Email.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .Select(g =>
            {
                var latest = g.MaxBy(o => o.CreatedAt)!;
                return new CrmContact(g.Key, latest.Name, latest.Phone, g.LongCount(), g.Sum(o => o.Total), CatalogMapping.Iso(latest.CreatedAt));
            })
            .OrderByDescending(c => c.LifetimeValue)
            .ThenBy(c => c.Email, StringComparer.Ordinal)
            .Take(200)
            .ToList();
        var reminders = await repository.ActiveRemindersAsync(cancellationToken);
        return new CrmDashboard(contacts, [.. reminders.Select(CustomerReminderResponse.From)]);
    }

    public async Task<Result<CustomerReminderResponse>> Handle(CreateReminderCommand request, CancellationToken cancellationToken)
    {
        var reminder = CustomerReminder.Create(
            tenantContext.RequiredTenantId, request.CustomerEmail!, request.CustomerName!, request.CustomerPhone ?? string.Empty, request.Occasion!,
            Finance.FinanceDates.ParseOptional(request.NextDate)!.Value, request.Yearly ?? true, request.Notes ?? string.Empty, clock.GetUtcNow());
        if (reminder.IsFailure)
        {
            return reminder.Error;
        }

        repository.Add(reminder.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return CustomerReminderResponse.From(reminder.Value);
    }

    public async Task<Result<CustomerReminderResponse>> Handle(CompleteReminderCommand request, CancellationToken cancellationToken)
    {
        var reminder = await repository.GetAsync(request.ReminderId, cancellationToken);
        if (reminder is null)
        {
            return Error.NotFound("NOT_FOUND", "Lembrete não encontrado.");
        }

        reminder.Complete(clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return CustomerReminderResponse.From(reminder);
    }
}
