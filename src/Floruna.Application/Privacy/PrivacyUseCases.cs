using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Audit;
using Floruna.Domain.Customers;
using Floruna.Domain.Ordering;
using Floruna.Domain.Workshops;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Privacy;

// Direitos do titular (LGPD): exportação e eliminação, sempre dentro da loja da requisição (o filtro por loja é do DbContext).

public sealed record SubjectAccount(string Name, string Email, string Phone, string? CreatedAt);

public sealed record ExportedOrderItem(string Name, string? VariantLabel, int Quantity, long UnitPrice);

public sealed record ExportedOrder(
    string Id, string CreatedAt, string Status, string PaymentStatus, string CustomerName, string CustomerPhone, string? CustomerEmail, string DeliveryMethod,
    DeliveryAddress? Address, GiftCard? GiftCard, string? DeliveryDate, string? DeliveryTimeWindow, IReadOnlyList<ExportedOrderItem> Items,
    long Subtotal, long Discount, long DeliveryFee, long Total, string BuyerDocument);

public sealed record ExportedRegistration(string Id, string EventId, string Name, string Phone, string? Email);

public sealed record SubjectExport(string GeneratedAt, SubjectAccount? Account, IReadOnlyList<ExportedOrder> Orders, IReadOnlyList<ExportedRegistration> EventRegistrations);

public sealed record ErasureResult(int OrdersAnonymized, int RegistrationsDeleted, bool AccountDeleted);

/// <summary>Como achar os pedidos de um titular: pela conta, pelo e-mail e/ou pelo telefone usados na compra.</summary>
public sealed record OrderMatch(Guid? CustomerId, string? Email, string? Phone);

public interface IPrivacyStore
{
    Task<Customer?> FindCustomerAsync(Guid id, CancellationToken cancellationToken);

    Task<Customer?> FindCustomerByEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>Pedidos do titular, do mais recente ao mais antigo. Rastreados quando <paramref name="track"/> (para anonimizar).</summary>
    Task<IReadOnlyList<Order>> OrdersAsync(OrderMatch match, int limit, bool track, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkshopRegistration>> RegistrationsAsync(string? email, string? phone, int limit, bool track, CancellationToken cancellationToken);

    /// <summary>Anonimiza as carteiras de fidelidade (uma por e-mail) do titular. Devolve quantas existiam.</summary>
    Task<int> AnonymizeLoyaltyAsync(IReadOnlyCollection<string> emails, CancellationToken cancellationToken);

    void Remove(Customer customer);

    void Remove(IEnumerable<WorkshopRegistration> registrations);
}

public sealed record ExportMyDataCommand(Guid CustomerId, AuditActor Actor) : ICommand<SubjectExport>;

public sealed record EraseMyAccountCommand(Guid CustomerId, string? Password, AuditActor Actor) : ICommand<ErasureResult>;

public sealed record ExportSubjectCommand(string? Email, string? Phone, AuditActor Actor) : ICommand<SubjectExport>;

public sealed record EraseSubjectCommand(string? Email, string? Phone, AuditActor Actor) : ICommand<ErasureResult>;

public static class PrivacyErrors
{
    public static readonly Error CustomerNotFound = Error.NotFound("NOT_FOUND", "Cliente não encontrado.");

    public static readonly Error WrongPassword = Error.Unauthorized("AUTHENTICATION_REQUIRED", "Senha incorreta.");

    public static readonly Error ContactRequired = Error.Validation("VALIDATION_ERROR", "Informe o e-mail e/ou o telefone do titular.");

    public static Error OpenOrders(int open) => Error.Conflict(
        "CONFLICT",
        $"Existe(m) {open} pedido(s) em andamento. Conclua ou cancele antes de excluir os dados — apagar o endereço de uma entrega em curso perderia o pedido.");
}

internal sealed class EraseMyAccountValidator : AbstractValidator<EraseMyAccountCommand>
{
    public EraseMyAccountValidator() => RuleFor(x => x.Password).NotEmpty().WithMessage("Informe sua senha para confirmar a exclusão.");
}

internal sealed class SubjectContactValidator : AbstractValidator<ExportSubjectCommand>
{
    public SubjectContactValidator()
    {
        RuleFor(x => x.Email).EmailAddress().WithMessage("E-mail inválido.").When(x => x.Email is not null);
        RuleFor(x => x.Phone).MaximumLength(30);
    }
}

internal sealed class EraseSubjectValidator : AbstractValidator<EraseSubjectCommand>
{
    public EraseSubjectValidator()
    {
        RuleFor(x => x.Email).EmailAddress().WithMessage("E-mail inválido.").When(x => x.Email is not null);
        RuleFor(x => x.Phone).MaximumLength(30);
    }
}

internal sealed class PrivacyHandlers(IPrivacyStore store, IAuditRepository audit, IPasswordHasher passwordHasher, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<ExportMyDataCommand, SubjectExport>,
      ICommandHandler<EraseMyAccountCommand, ErasureResult>,
      ICommandHandler<ExportSubjectCommand, SubjectExport>,
      ICommandHandler<EraseSubjectCommand, ErasureResult>
{
    private const int ExportLimit = 1_000;

    public async Task<Result<SubjectExport>> Handle(ExportMyDataCommand request, CancellationToken cancellationToken)
    {
        var customer = await store.FindCustomerAsync(request.CustomerId, cancellationToken);
        if (customer is null)
        {
            return PrivacyErrors.CustomerNotFound;
        }

        var phone = customer.Phone.Length > 0 ? customer.Phone : null;
        var result = await BuildExportAsync(customer, new OrderMatch(request.CustomerId, customer.Email.Value, null), customer.Email.Value, phone, cancellationToken);
        audit.Add(AuditEntry.Record(tenantContext.RequiredTenantId, "lgpd.export", request.Actor, "customer", request.CustomerId.ToString(), "Exportação de dados solicitada pelo titular.", clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return result;
    }

    public async Task<Result<SubjectExport>> Handle(ExportSubjectCommand request, CancellationToken cancellationToken)
    {
        var contact = Normalize(request.Email, request.Phone);
        if (contact.IsFailure)
        {
            return contact.Error;
        }

        var (email, phone) = contact.Value;
        var account = email is null ? null : await store.FindCustomerByEmailAsync(email, cancellationToken);
        var result = await BuildExportAsync(account, new OrderMatch(null, email, phone), email, phone, cancellationToken);
        audit.Add(AuditEntry.Record(tenantContext.RequiredTenantId, "lgpd.export", request.Actor, "subject", account?.Id.ToString() ?? string.Empty, "Exportação de dados de titular executada pelo painel.", clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return result;
    }

    public async Task<Result<ErasureResult>> Handle(EraseMyAccountCommand request, CancellationToken cancellationToken)
    {
        var customer = await store.FindCustomerAsync(request.CustomerId, cancellationToken);
        if (customer is null)
        {
            return PrivacyErrors.CustomerNotFound;
        }

        if (!passwordHasher.Verify(request.Password!, customer.PasswordHash))
        {
            return PrivacyErrors.WrongPassword;
        }

        var phone = customer.Phone.Length > 0 ? customer.Phone : null;
        return await EraseAsync(
            new OrderMatch(request.CustomerId, customer.Email.Value, null), customer.Email.Value, phone, customer, request.Actor, "customer", request.CustomerId.ToString(),
            (orders, regs) => $"Conta excluída a pedido do titular; {orders} pedido(s) anonimizado(s), {regs} inscrição(ões) removida(s).", cancellationToken);
    }

    public async Task<Result<ErasureResult>> Handle(EraseSubjectCommand request, CancellationToken cancellationToken)
    {
        var contact = Normalize(request.Email, request.Phone);
        if (contact.IsFailure)
        {
            return contact.Error;
        }

        var (email, phone) = contact.Value;
        var account = email is null ? null : await store.FindCustomerByEmailAsync(email, cancellationToken);
        var match = account is null ? new OrderMatch(null, email, phone) : new OrderMatch(account.Id.Value, account.Email.Value, null);
        return await EraseAsync(
            match, email, phone, account, request.Actor, "subject", account?.Id.ToString() ?? string.Empty,
            (orders, regs) => $"Titular anonimizado pelo painel; {orders} pedido(s) anonimizado(s), {regs} inscrição(ões) removida(s), conta {(account is null ? "inexistente" : "excluída")}.",
            cancellationToken);
    }

    private static Result<(string? Email, string? Phone)> Normalize(string? email, string? phone)
    {
        var e = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        var p = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        return e is null && p is null ? PrivacyErrors.ContactRequired : (e, p);
    }

    private async Task<Result<ErasureResult>> EraseAsync(
        OrderMatch match, string? email, string? phone, Customer? account, AuditActor actor, string entity, string entityId,
        Func<int, int, string> summary, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync<Result<ErasureResult>>(async ct =>
        {
            var orders = await store.OrdersAsync(match, int.MaxValue, track: true, ct);
            var open = orders.Count(o => !o.IsSettled);
            if (open > 0)
            {
                return PrivacyErrors.OpenOrders(open);
            }

            var now = clock.GetUtcNow();
            // Os e-mails do titular são lidos ANTES de anonimizar os pedidos (que os apagam): é por eles que se acha a carteira de fidelidade.
            var emails = new[] { email, account?.Email.Value }.Concat(orders.Select(o => o.Customer.Email))
                .Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
            foreach (var order in orders)
            {
                order.ErasePersonalData(now);
            }

            await store.AnonymizeLoyaltyAsync(emails, ct);

            var registrations = await store.RegistrationsAsync(email, phone, int.MaxValue, track: true, ct);
            store.Remove(registrations);
            if (account is not null)
            {
                store.Remove(account);
            }

            audit.Add(AuditEntry.Record(tenantContext.RequiredTenantId, "lgpd.erase", actor, entity, entityId, summary(orders.Count, registrations.Count), now));
            await unitOfWork.SaveChangesAsync(ct);
            return new ErasureResult(orders.Count, registrations.Count, account is not null);
        }, cancellationToken);

    private async Task<SubjectExport> BuildExportAsync(Customer? account, OrderMatch match, string? email, string? phone, CancellationToken cancellationToken)
    {
        var orders = await store.OrdersAsync(match, ExportLimit, track: false, cancellationToken);
        var registrations = await store.RegistrationsAsync(email, phone, ExportLimit, track: false, cancellationToken);
        return new SubjectExport(
            CatalogMapping.Iso(clock.GetUtcNow()),
            account is null ? null : new SubjectAccount(account.Name, account.Email.Value, account.Phone, CatalogMapping.Iso(account.CreatedAt)),
            [.. orders.Select(o => new ExportedOrder(
                o.Id.ToString(), CatalogMapping.Iso(o.CreatedAt), OrderStatusContract.ToContract(o.Status), o.PaymentStatus, o.Customer.Name, o.Customer.Phone, o.Customer.Email,
                o.DeliveryMethod.ToString().ToLowerInvariant(), o.Address, o.GiftCard, o.DeliveryDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                o.DeliveryWindow?.ToString().ToLowerInvariant(), [.. o.Items.Select(i => new ExportedOrderItem(i.Name, i.VariantLabel, i.Quantity, i.UnitPriceCents))],
                o.SubtotalCents, o.DiscountCents, o.DeliveryFeeCents, o.TotalCents, o.BuyerDocument))],
            [.. registrations.Select(r => new ExportedRegistration(r.Id.ToString(), r.WorkshopId.ToString(), r.Name, r.Phone, r.Email))]);
    }
}
