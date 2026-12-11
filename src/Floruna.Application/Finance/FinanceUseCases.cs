using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Domain.Finance;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Finance;

/// <summary>Escrita do financeiro (agregados travados por linha onde há saldo em jogo).</summary>
public interface IFinanceRepository
{
    void Add(Supplier supplier);

    void Add(FinancialEntry entry);

    void Add(FinancialSettlement settlement);

    void Add(PurchaseOrder purchase);

    void Add(GoodsReceipt receipt);

    /// <summary>Plano de contas e contas padrão da loja (idempotente; corrida resolvida pelo índice único).</summary>
    Task EnsureDefaultsAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Títulos com saldo e vencimento no passado viram <c>overdue</c> (como o Nest faz a cada leitura).</summary>
    Task MarkOverdueAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<Supplier?> GetSupplierAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Título TRAVADO (<c>FOR UPDATE</c>): exige transação.</summary>
    Task<FinancialEntry?> GetEntryForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<FinancialEntry?> FindEntryBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken);

    Task<FinancialSettlement?> GetSettlementAsync(Guid id, CancellationToken cancellationToken);

    Task<FinancialSettlement?> FindSettlementBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken);

    Task<bool> CashAccountExistsAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> CategoryExistsAsync(Guid id, CancellationToken cancellationToken);

    Task<Guid?> CategoryIdBySystemKeyAsync(string systemKey, CancellationToken cancellationToken);

    /// <summary>Compra TRAVADA (<c>FOR UPDATE</c>): exige transação.</summary>
    Task<PurchaseOrder?> GetPurchaseForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<GoodsReceipt?> FindReceiptByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    Task<IReadOnlyList<GoodsReceipt>> ReceiptsOfAsync(Guid purchaseOrderId, CancellationToken cancellationToken);
}

/// <summary>Leituras do financeiro (projeções, sem rastrear).</summary>
public interface IFinanceQueries
{
    Task<IReadOnlyList<SupplierResponse>> SuppliersAsync(CancellationToken cancellationToken);

    Task<FinanceConfiguration> ConfigurationAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<FinancialEntryResponse>> EntriesAsync(string? direction, string? status, CancellationToken cancellationToken);

    Task<IReadOnlyList<DashboardSummaryRow>> OpenSummaryAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<DirectionAmountRow>> RealizedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    Task<IReadOnlyList<DirectionAmountRow>> ProjectedUntilAsync(DateTimeOffset until, CancellationToken cancellationToken);

    Task<IReadOnlyList<CashFlowRow>> CashFlowAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    Task<IReadOnlyList<PurchaseOrderResponse>> PurchasesAsync(CancellationToken cancellationToken);

    Task<PurchaseOrderResponse?> PurchaseAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<PurchaseSuggestion>> SuggestionsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<GoodsReceiptResponse>> ReceiptsAsync(Guid purchaseOrderId, CancellationToken cancellationToken);
}

// ── Mensagens ──

public sealed record GetFinanceConfigurationQuery : IQuery<FinanceConfiguration>;

public sealed record GetFinanceDashboardQuery : IQuery<FinanceDashboard>;

public sealed record GetCashFlowQuery(string? From, string? To) : IQuery<IReadOnlyList<CashFlowRow>>;

public sealed record ListFinancialEntriesQuery(string? Direction, string? Status) : IQuery<IReadOnlyList<FinancialEntryResponse>>;

public sealed record CreateFinancialEntryCommand(
    string? Direction, string? Description, string? CounterpartType, string? CounterpartId, string? CounterpartName, string? CategoryId,
    string? DueDate, string? CompetenceDate, long Amount, string? Notes, string By) : ICommand<FinancialEntryResponse>;

public sealed record SettleFinancialEntryCommand(
    Guid EntryId, long Amount, string? OccurredAt, string? CashAccountId, string? PaymentMethod, string? Note, string By) : ICommand<FinancialSettlementResponse>;

public sealed record ReverseSettlementCommand(Guid SettlementId, string? Reason, string By) : ICommand<FinancialSettlementResponse>;

public sealed record CancelFinancialEntryCommand(Guid EntryId, string? Reason) : ICommand<FinancialEntryResponse>;

public sealed record ListSuppliersQuery : IQuery<IReadOnlyList<SupplierResponse>>;

public sealed record CreateSupplierCommand(
    string? Name, string? TradeName, string? Document, string? Email, string? Phone, string? ContactName, string? Address, string? PaymentTerms,
    string? Notes) : ICommand<SupplierResponse>;

public sealed record ArchiveSupplierCommand(Guid SupplierId) : ICommand<SupplierResponse>;

public sealed record ListPurchasesQuery : IQuery<IReadOnlyList<PurchaseOrderResponse>>;

public sealed record GetPurchaseSuggestionsQuery : IQuery<IReadOnlyList<PurchaseSuggestion>>;

public sealed record ListPurchaseReceiptsQuery(Guid? PurchaseOrderId) : IQuery<IReadOnlyList<GoodsReceiptResponse>>;

public sealed record PurchaseItemInput(string? ProductId, int Quantity, long UnitCost, string? ExpiresAt);

public sealed record PurchaseInstallmentInput(string? DueDate, long Amount);

public sealed record CreatePurchaseCommand(
    string? SupplierId, IReadOnlyList<PurchaseItemInput>? Items, long? FreightAmount, long? DiscountAmount, string? ExpectedAt,
    IReadOnlyList<PurchaseInstallmentInput>? PaymentPlan, string? Notes, string By) : ICommand<PurchaseOrderResponse>;

public sealed record OrderPurchaseCommand(Guid PurchaseOrderId) : ICommand<PurchaseOrderResponse>;

public sealed record ReceivePurchaseItemInput(string? ProductId, int Quantity, string? ExpiresAt, long? UnitCost);

public sealed record ReceivePurchaseCommand(
    Guid PurchaseOrderId, IReadOnlyList<ReceivePurchaseItemInput>? Items, string? IdempotencyKey, string? Notes, string By) : ICommand<PurchaseOrderResponse>;

// ── Validação (equivale ao class-validator dos DTOs do Nest) ──

internal static class FinanceDates
{
    /// <summary>ISO 8601; data sem hora é meia-noite UTC (como <c>new Date('2026-12-01')</c> no Node).</summary>
    public static bool TryParse(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);

    public static bool IsValid(string? value) => TryParse(value, out _);

    public static bool IsValidOrEmpty(string? value) => string.IsNullOrEmpty(value) || IsValid(value);

    public static DateTimeOffset? ParseOptional(string? value) => TryParse(value, out var parsed) ? parsed : null;

    public static bool IsGuid(string? value) => Guid.TryParse(value, out _);
}

internal sealed class CreateFinancialEntryValidator : AbstractValidator<CreateFinancialEntryCommand>
{
    public CreateFinancialEntryValidator()
    {
        RuleFor(x => x.Direction).Must(FinanceDirection.IsValid).WithMessage("direction deve ser payable ou receivable.");
        RuleFor(x => x.Description).NotEmpty().MaximumLength(300);
        RuleFor(x => x.DueDate).Must(FinanceDates.IsValid).WithMessage("dueDate deve ser uma data ISO 8601.");
        RuleFor(x => x.CompetenceDate).Must(FinanceDates.IsValidOrEmpty).WithMessage("competenceDate deve ser uma data ISO 8601.");
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(1);
        RuleFor(x => x.CategoryId).Must(c => string.IsNullOrEmpty(c) || FinanceDates.IsGuid(c)).WithMessage("categoryId inválido.");
        RuleFor(x => x.CounterpartName).MaximumLength(200);
        RuleFor(x => x.CounterpartType).MaximumLength(32);
        RuleFor(x => x.CounterpartId).MaximumLength(64);
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

internal sealed class SettleFinancialEntryValidator : AbstractValidator<SettleFinancialEntryCommand>
{
    public SettleFinancialEntryValidator()
    {
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(1);
        RuleFor(x => x.OccurredAt).Must(FinanceDates.IsValid).WithMessage("occurredAt deve ser uma data ISO 8601.");
        RuleFor(x => x.CashAccountId).Must(FinanceDates.IsGuid).WithMessage("cashAccountId inválido.");
        RuleFor(x => x.PaymentMethod).NotEmpty().MaximumLength(32);
        RuleFor(x => x.Note).MaximumLength(500);
    }
}

internal sealed class CreateSupplierValidator : AbstractValidator<CreateSupplierCommand>
{
    public CreateSupplierValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Email).EmailAddress().When(x => !string.IsNullOrEmpty(x.Email));
        RuleFor(x => x.Document).MaximumLength(32);
        RuleFor(x => x.TradeName).MaximumLength(120);
        RuleFor(x => x.Phone).MaximumLength(40);
        RuleFor(x => x.ContactName).MaximumLength(120);
        RuleFor(x => x.Address).MaximumLength(300);
        RuleFor(x => x.PaymentTerms).MaximumLength(200);
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

internal sealed class CreatePurchaseValidator : AbstractValidator<CreatePurchaseCommand>
{
    public CreatePurchaseValidator()
    {
        RuleFor(x => x.SupplierId).Must(FinanceDates.IsGuid).WithMessage("Fornecedor inválido.");
        RuleFor(x => x.Items).NotEmpty().Must(i => i is null || i.Count <= 200).WithMessage("Informe de 1 a 200 itens.");
        RuleForEach(x => x.Items).ChildRules(i =>
        {
            i.RuleFor(x => x.ProductId).Must(FinanceDates.IsGuid).WithMessage("Produto inválido.");
            i.RuleFor(x => x.Quantity).InclusiveBetween(1, 100_000);
            i.RuleFor(x => x.UnitCost).GreaterThanOrEqualTo(0);
            i.RuleFor(x => x.ExpiresAt).Must(FinanceDates.IsValidOrEmpty).WithMessage("expiresAt deve ser uma data ISO 8601.");
        });
        RuleFor(x => x.FreightAmount).GreaterThanOrEqualTo(0).When(x => x.FreightAmount is not null);
        RuleFor(x => x.DiscountAmount).GreaterThanOrEqualTo(0).When(x => x.DiscountAmount is not null);
        RuleFor(x => x.ExpectedAt).Must(FinanceDates.IsValidOrEmpty).WithMessage("expectedAt deve ser uma data ISO 8601.");
        RuleFor(x => x.PaymentPlan).NotNull().Must(p => p is null || p.Count <= 60).WithMessage("Informe as parcelas (até 60).");
        RuleForEach(x => x.PaymentPlan).ChildRules(p =>
        {
            p.RuleFor(x => x.DueDate).Must(FinanceDates.IsValid).WithMessage("dueDate deve ser uma data ISO 8601.");
            p.RuleFor(x => x.Amount).GreaterThanOrEqualTo(1);
        });
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

internal sealed class ReceivePurchaseValidator : AbstractValidator<ReceivePurchaseCommand>
{
    public ReceivePurchaseValidator()
    {
        RuleFor(x => x.Items).NotEmpty().Must(i => i is null || i.Count <= 200).WithMessage("Informe de 1 a 200 itens.");
        RuleForEach(x => x.Items).ChildRules(i =>
        {
            i.RuleFor(x => x.ProductId).Must(FinanceDates.IsGuid).WithMessage("Produto inválido.");
            i.RuleFor(x => x.Quantity).InclusiveBetween(1, 100_000);
            i.RuleFor(x => x.UnitCost).GreaterThanOrEqualTo(0).When(x => x.UnitCost is not null);
            i.RuleFor(x => x.ExpiresAt).Must(FinanceDates.IsValidOrEmpty).WithMessage("expiresAt deve ser uma data ISO 8601.");
        });
        // Obrigatória: sem ela, um segundo clique em "receber" daria entrada no estoque duas vezes.
        RuleFor(x => x.IdempotencyKey).NotEmpty().Length(6, 120);
        RuleFor(x => x.Notes).MaximumLength(300);
    }
}

// ── Leituras ──

internal sealed class FinanceQueryHandlers(IFinanceRepository repository, IFinanceQueries queries, ITenantContext tenantContext, TimeProvider clock)
    : IQueryHandler<GetFinanceConfigurationQuery, FinanceConfiguration>,
      IQueryHandler<GetFinanceDashboardQuery, FinanceDashboard>,
      IQueryHandler<GetCashFlowQuery, IReadOnlyList<CashFlowRow>>,
      IQueryHandler<ListFinancialEntriesQuery, IReadOnlyList<FinancialEntryResponse>>,
      IQueryHandler<ListSuppliersQuery, IReadOnlyList<SupplierResponse>>,
      IQueryHandler<ListPurchasesQuery, IReadOnlyList<PurchaseOrderResponse>>,
      IQueryHandler<GetPurchaseSuggestionsQuery, IReadOnlyList<PurchaseSuggestion>>,
      IQueryHandler<ListPurchaseReceiptsQuery, IReadOnlyList<GoodsReceiptResponse>>
{
    private TimeZoneInfo Zone => tenantContext.Tenant?.TimeZoneInfo ?? TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public async Task<Result<FinanceConfiguration>> Handle(GetFinanceConfigurationQuery request, CancellationToken cancellationToken)
    {
        await repository.EnsureDefaultsAsync(clock.GetUtcNow(), cancellationToken);
        return await queries.ConfigurationAsync(cancellationToken);
    }

    public async Task<Result<FinanceDashboard>> Handle(GetFinanceDashboardQuery request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await repository.EnsureDefaultsAsync(now, cancellationToken);
        await repository.MarkOverdueAsync(now, cancellationToken);
        var local = TimeZoneInfo.ConvertTime(now, Zone);
        var monthStart = new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, local.Offset).ToUniversalTime();
        return new FinanceDashboard(
            await queries.OpenSummaryAsync(cancellationToken),
            await queries.RealizedSinceAsync(monthStart, cancellationToken),
            await queries.ProjectedUntilAsync(now.AddDays(30), cancellationToken),
            (await queries.ConfigurationAsync(cancellationToken)).Accounts);
    }

    public async Task<Result<IReadOnlyList<CashFlowRow>>> Handle(GetCashFlowQuery request, CancellationToken cancellationToken)
    {
        // Padrão do Nest: do primeiro dia do mês corrente até o último dia do mês+2.
        var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Zone);
        var monthStart = new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset from = monthStart, to = monthStart.AddMonths(3).AddDays(-1);
        if ((!string.IsNullOrEmpty(request.From) && !FinanceDates.TryParse(request.From, out from))
            || (!string.IsNullOrEmpty(request.To) && !FinanceDates.TryParse(request.To, out to)))
        {
            return FinanceErrors.Invalid("from/to devem ser datas ISO 8601.");
        }

        return Result.Success(await queries.CashFlowAsync(from, to, cancellationToken));
    }

    public async Task<Result<IReadOnlyList<FinancialEntryResponse>>> Handle(ListFinancialEntriesQuery request, CancellationToken cancellationToken)
    {
        await repository.MarkOverdueAsync(clock.GetUtcNow(), cancellationToken);
        return Result.Success(await queries.EntriesAsync(Blank(request.Direction), Blank(request.Status), cancellationToken));
    }

    public async Task<Result<IReadOnlyList<SupplierResponse>>> Handle(ListSuppliersQuery request, CancellationToken cancellationToken) =>
        Result.Success(await queries.SuppliersAsync(cancellationToken));

    public async Task<Result<IReadOnlyList<PurchaseOrderResponse>>> Handle(ListPurchasesQuery request, CancellationToken cancellationToken) =>
        Result.Success(await queries.PurchasesAsync(cancellationToken));

    public async Task<Result<IReadOnlyList<PurchaseSuggestion>>> Handle(GetPurchaseSuggestionsQuery request, CancellationToken cancellationToken) =>
        Result.Success(await queries.SuggestionsAsync(cancellationToken));

    public async Task<Result<IReadOnlyList<GoodsReceiptResponse>>> Handle(ListPurchaseReceiptsQuery request, CancellationToken cancellationToken) =>
        request.PurchaseOrderId is { } id
            ? Result.Success(await queries.ReceiptsAsync(id, cancellationToken))
            : Result.Success<IReadOnlyList<GoodsReceiptResponse>>([]); // id malformado: lista vazia, como no Nest

    private static string? Blank(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

// ── Títulos e baixas ──

internal sealed class FinancialEntryHandlers(IFinanceRepository repository, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : ICommandHandler<CreateFinancialEntryCommand, FinancialEntryResponse>,
      ICommandHandler<SettleFinancialEntryCommand, FinancialSettlementResponse>,
      ICommandHandler<ReverseSettlementCommand, FinancialSettlementResponse>,
      ICommandHandler<CancelFinancialEntryCommand, FinancialEntryResponse>
{
    public async Task<Result<FinancialEntryResponse>> Handle(CreateFinancialEntryCommand request, CancellationToken cancellationToken)
    {
        Guid? categoryId = Guid.TryParse(request.CategoryId, out var parsed) ? parsed : null;
        if (categoryId is { } id && !await repository.CategoryExistsAsync(id, cancellationToken))
        {
            return FinanceErrors.Invalid("Categoria inválida.");
        }

        var now = clock.GetUtcNow();
        var draft = new FinancialEntryDraft(
            request.Direction!, request.Description!, request.CounterpartType ?? "other", request.CounterpartId ?? string.Empty,
            request.CounterpartName ?? string.Empty, categoryId, FinanceDates.ParseOptional(request.DueDate)!.Value,
            FinanceDates.ParseOptional(request.CompetenceDate), request.Amount, request.Notes ?? string.Empty);
        var entry = FinancialEntry.Create(tenantContext.RequiredTenantId, draft, new FinancialOrigin("manual", string.Empty, 1, $"manual:{Guid.NewGuid()}"), request.By, now);
        if (entry.IsFailure)
        {
            return entry.Error;
        }

        repository.Add(entry.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return FinancialEntryResponse.From(entry.Value);
    }

    public async Task<Result<FinancialSettlementResponse>> Handle(SettleFinancialEntryCommand request, CancellationToken cancellationToken)
    {
        var accountId = Guid.Parse(request.CashAccountId!);
        if (!await repository.CashAccountExistsAsync(accountId, cancellationToken))
        {
            return FinanceErrors.Invalid("Conta inválida.");
        }

        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            // Trava o título: duas baixas simultâneas nunca passam do saldo.
            var entry = await repository.GetEntryForUpdateAsync(request.EntryId, ct);
            if (entry is null)
            {
                return Result.Failure<FinancialSettlementResponse>(FinanceErrors.InvalidSettlement);
            }

            var now = clock.GetUtcNow();
            var settled = entry.Settle(request.Amount, now);
            if (settled.IsFailure)
            {
                return Result.Failure<FinancialSettlementResponse>(settled.Error);
            }

            var settlement = FinancialSettlement.ForEntry(
                tenantContext.RequiredTenantId, entry.Id, request.Amount, FinanceDates.ParseOptional(request.OccurredAt)!.Value, accountId,
                request.PaymentMethod!, $"manual-settlement:{Guid.NewGuid()}", request.Note ?? string.Empty, request.By, now);
            repository.Add(settlement);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(FinancialSettlementResponse.From(settlement));
        }, cancellationToken);
    }

    public async Task<Result<FinancialSettlementResponse>> Handle(ReverseSettlementCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var original = await repository.GetSettlementAsync(request.SettlementId, ct);
            if (original is null || original.Type != FinancialSettlementType.Settlement)
            {
                return Result.Failure<FinancialSettlementResponse>(FinanceErrors.SettlementNotFound);
            }

            var entry = await repository.GetEntryForUpdateAsync(original.EntryId, ct);
            if (entry is null)
            {
                return Result.Failure<FinancialSettlementResponse>(FinanceErrors.EntryNotFound);
            }

            // Depois da trava: um estorno repetido devolve o primeiro, nunca devolve o saldo duas vezes.
            if (await repository.FindSettlementBySourceKeyAsync($"reversal:{original.Id}", ct) is { } existing)
            {
                return Result.Success(FinancialSettlementResponse.From(existing));
            }

            var now = clock.GetUtcNow();
            entry.Reverse(original.Amount, now);
            var reversal = original.ReversalOf(request.Reason ?? string.Empty, request.By, now);
            repository.Add(reversal);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(FinancialSettlementResponse.From(reversal));
        }, cancellationToken);

    public async Task<Result<FinancialEntryResponse>> Handle(CancelFinancialEntryCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var entry = await repository.GetEntryForUpdateAsync(request.EntryId, ct);
            if (entry is null)
            {
                return Result.Failure<FinancialEntryResponse>(FinanceErrors.EntryNotFound);
            }

            var canceled = entry.Cancel((request.Reason ?? string.Empty).Trim(), clock.GetUtcNow());
            if (canceled.IsFailure)
            {
                return Result.Failure<FinancialEntryResponse>(canceled.Error);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(FinancialEntryResponse.From(entry));
        }, cancellationToken);
}

// ── Fornecedores ──

internal sealed class SupplierHandlers(IFinanceRepository repository, IUnitOfWork unitOfWork, ITenantContext tenantContext, TimeProvider clock)
    : ICommandHandler<CreateSupplierCommand, SupplierResponse>,
      ICommandHandler<ArchiveSupplierCommand, SupplierResponse>
{
    public async Task<Result<SupplierResponse>> Handle(CreateSupplierCommand request, CancellationToken cancellationToken)
    {
        var supplier = Supplier.Create(tenantContext.RequiredTenantId, new SupplierData(
            request.Name ?? string.Empty, request.TradeName ?? string.Empty, request.Document ?? string.Empty, request.Email ?? string.Empty,
            request.Phone ?? string.Empty, request.ContactName ?? string.Empty, request.Address ?? string.Empty, request.PaymentTerms ?? string.Empty,
            request.Notes ?? string.Empty), clock.GetUtcNow());
        if (supplier.IsFailure)
        {
            return supplier.Error;
        }

        repository.Add(supplier.Value);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Error.Conflict("CONFLICT", "Já existe um fornecedor com este documento.");
        }

        return SupplierResponse.From(supplier.Value);
    }

    public async Task<Result<SupplierResponse>> Handle(ArchiveSupplierCommand request, CancellationToken cancellationToken)
    {
        var supplier = await repository.GetSupplierAsync(request.SupplierId, cancellationToken);
        if (supplier is null)
        {
            return FinanceErrors.SupplierNotFound;
        }

        supplier.Archive(clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return SupplierResponse.From(supplier);
    }
}
