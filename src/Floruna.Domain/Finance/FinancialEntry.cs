using Floruna.SharedKernel;

namespace Floruna.Domain.Finance;

/// <summary>Valores do contrato (strings do Nest): viajam no JSON e o painel os lê.</summary>
public static class FinanceDirection
{
    public const string Payable = "payable";
    public const string Receivable = "receivable";

    public static bool IsValid(string? value) => value is Payable or Receivable;
}

public static class FinancialEntryStatus
{
    public const string Scheduled = "scheduled";
    public const string Partial = "partial";
    public const string Settled = "settled";
    public const string Overdue = "overdue";
    public const string Canceled = "canceled";

    public static readonly IReadOnlyList<string> All = [Scheduled, Partial, Settled, Overdue, Canceled];

    /// <summary>Ainda há saldo a pagar/receber.</summary>
    public static readonly IReadOnlyList<string> Open = [Scheduled, Partial, Overdue];
}

/// <summary>De onde o título nasceu. <see cref="SourceKey"/> é única por loja: torna a geração idempotente.</summary>
public sealed record FinancialOrigin(string Type, string Id, int Installment, string SourceKey);

/// <summary>
/// Título a pagar ou a receber. Os saldos são derivados das baixas: <c>open = net − settled</c>,
/// e o estado segue o saldo (parcial, quitado, vencido). Dinheiro sempre em centavos.
/// </summary>
public sealed class FinancialEntry : AggregateRoot<Guid>, ITenantOwned
{
    private FinancialEntry()
        : base(Guid.Empty)
    {
        Direction = string.Empty;
        Description = string.Empty;
        CounterpartType = string.Empty;
        CounterpartId = string.Empty;
        CounterpartName = string.Empty;
        Status = string.Empty;
        OriginType = OriginId = OriginSourceKey = string.Empty;
        Notes = string.Empty;
        CreatedBy = string.Empty;
        CancellationReason = string.Empty;
    }

    private FinancialEntry(TenantId tenantId, FinancialEntryDraft draft, FinancialOrigin origin, string createdBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Direction = draft.Direction;
        Description = draft.Description.Trim();
        CounterpartType = draft.CounterpartType;
        CounterpartId = draft.CounterpartId;
        CounterpartName = draft.CounterpartName;
        CategoryId = draft.CategoryId;
        CompetenceDate = draft.CompetenceDate ?? now;
        IssueDate = now;
        DueDate = draft.DueDate;
        OriginalAmount = draft.Amount;
        NetAmount = draft.Amount;
        OpenAmount = draft.Amount;
        Status = FinancialEntryStatus.Scheduled;
        OriginType = origin.Type;
        OriginId = origin.Id;
        OriginInstallment = origin.Installment;
        OriginSourceKey = origin.SourceKey;
        Notes = draft.Notes;
        CreatedBy = createdBy;
        CancellationReason = string.Empty;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Direction { get; private set; }

    public string Description { get; private set; }

    public string CounterpartType { get; private set; }

    public string CounterpartId { get; private set; }

    public string CounterpartName { get; private set; }

    public Guid? CategoryId { get; private set; }

    public DateTimeOffset CompetenceDate { get; private set; }

    public DateTimeOffset IssueDate { get; private set; }

    public DateTimeOffset DueDate { get; private set; }

    public long OriginalAmount { get; private set; }

    public long DiscountAmount { get; private set; }

    public long InterestAmount { get; private set; }

    public long FineAmount { get; private set; }

    public long NetAmount { get; private set; }

    public long SettledAmount { get; private set; }

    public long OpenAmount { get; private set; }

    public string Status { get; private set; }

    public string OriginType { get; private set; }

    public string OriginId { get; private set; }

    public int OriginInstallment { get; private set; }

    /// <summary>Única por loja: gerar o mesmo título de novo nunca duplica.</summary>
    public string OriginSourceKey { get; private set; }

    public FinancialOrigin Origin => new(OriginType, OriginId, OriginInstallment, OriginSourceKey);

    public string Notes { get; private set; }

    public string CreatedBy { get; private set; }

    public DateTimeOffset? CanceledAt { get; private set; }

    public string CancellationReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<FinancialEntry> Create(TenantId tenantId, FinancialEntryDraft draft, FinancialOrigin origin, string createdBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(origin);
        if (!FinanceDirection.IsValid(draft.Direction))
        {
            return FinanceErrors.Invalid("direction deve ser payable ou receivable.");
        }

        if (string.IsNullOrWhiteSpace(draft.Description))
        {
            return FinanceErrors.Invalid("Informe a descrição.");
        }

        return draft.Amount < 1
            ? FinanceErrors.Invalid("O valor deve ser de pelo menos 1 centavo.")
            : new FinancialEntry(tenantId, draft, origin, createdBy, now);
    }

    /// <summary>Baixa (total ou parcial). Recusa título cancelado/quitado ou valor acima do saldo.</summary>
    public Result Settle(long amount, DateTimeOffset now)
    {
        if (amount < 1 || Status is FinancialEntryStatus.Canceled or FinancialEntryStatus.Settled || amount > OpenAmount)
        {
            return FinanceErrors.InvalidSettlement;
        }

        SettledAmount += amount;
        OpenAmount -= amount;
        Status = OpenAmount == 0 ? FinancialEntryStatus.Settled : FinancialEntryStatus.Partial;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Estorno de uma baixa: o valor volta a ficar em aberto; sem nenhuma baixa, volta a agendado ou vencido.</summary>
    public void Reverse(long amount, DateTimeOffset now)
    {
        SettledAmount -= amount;
        OpenAmount += amount;
        Status = SettledAmount == 0
            ? (DueDate < now ? FinancialEntryStatus.Overdue : FinancialEntryStatus.Scheduled)
            : FinancialEntryStatus.Partial;
        UpdatedAt = now;
    }

    public Result Cancel(string reason, DateTimeOffset now)
    {
        if (SettledAmount > 0)
        {
            return FinanceErrors.Invalid("Estorne as baixas antes de cancelar.");
        }

        Status = FinancialEntryStatus.Canceled;
        CanceledAt = now;
        CancellationReason = reason;
        UpdatedAt = now;
        return Result.Success();
    }
}

/// <summary>Dados de um título novo (manual ou gerado por compra).</summary>
public sealed record FinancialEntryDraft(
    string Direction, string Description, string CounterpartType, string CounterpartId, string CounterpartName,
    Guid? CategoryId, DateTimeOffset DueDate, DateTimeOffset? CompetenceDate, long Amount, string Notes);

public static class FinancialSettlementType
{
    public const string Settlement = "settlement";
    public const string Reversal = "reversal";
}

/// <summary>Baixa ou estorno de um título. Append-only: estorno é outra linha, nunca edição.</summary>
public sealed class FinancialSettlement : Entity<Guid>, ITenantOwned
{
    private FinancialSettlement()
        : base(Guid.Empty)
    {
        Type = string.Empty;
        PaymentMethod = string.Empty;
        Provider = string.Empty;
        ProviderReference = string.Empty;
        CashSessionId = string.Empty;
        SourceKey = string.Empty;
        Note = string.Empty;
        CreatedBy = string.Empty;
    }

    private FinancialSettlement(
        TenantId tenantId, Guid entryId, string type, long amount, DateTimeOffset occurredAt, Guid cashAccountId,
        string paymentMethod, string sourceKey, Guid? reversedSettlementId, string note, string createdBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        EntryId = entryId;
        Type = type;
        Amount = amount;
        OccurredAt = occurredAt;
        CashAccountId = cashAccountId;
        PaymentMethod = paymentMethod;
        Provider = string.Empty;
        ProviderReference = string.Empty;
        CashSessionId = string.Empty;
        SourceKey = sourceKey;
        ReversedSettlementId = reversedSettlementId;
        Note = note;
        CreatedBy = createdBy;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid EntryId { get; private set; }

    public string Type { get; private set; }

    public long Amount { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public Guid CashAccountId { get; private set; }

    public string PaymentMethod { get; private set; }

    public string Provider { get; private set; }

    public string ProviderReference { get; private set; }

    public string CashSessionId { get; private set; }

    /// <summary>Única por loja: repetir a mesma baixa/estorno não conta duas vezes.</summary>
    public string SourceKey { get; private set; }

    public Guid? ReversedSettlementId { get; private set; }

    public string Note { get; private set; }

    public string CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static FinancialSettlement ForEntry(
        TenantId tenantId, Guid entryId, long amount, DateTimeOffset occurredAt, Guid cashAccountId, string paymentMethod,
        string sourceKey, string note, string createdBy, DateTimeOffset now) =>
        new(tenantId, entryId, FinancialSettlementType.Settlement, amount, occurredAt, cashAccountId, paymentMethod, sourceKey, null, note, createdBy, now);

    public FinancialSettlement ReversalOf(string reason, string createdBy, DateTimeOffset now) =>
        new(TenantId, EntryId, FinancialSettlementType.Reversal, Amount, now, CashAccountId, PaymentMethod, $"reversal:{Id}", Id, reason, createdBy, now);
}

/// <summary>Categoria do plano de contas. As de sistema (<see cref="SystemKey"/>) nascem na primeira leitura.</summary>
public sealed class FinancialCategory : Entity<Guid>, ITenantOwned
{
    private FinancialCategory()
        : base(Guid.Empty)
    {
        Direction = string.Empty;
        Name = string.Empty;
        Color = string.Empty;
        SystemKey = string.Empty;
    }

    public FinancialCategory(TenantId tenantId, string direction, string name, string systemKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Direction = direction;
        Name = name;
        Color = "#7a2e3d";
        Active = true;
        SystemKey = systemKey;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    /// <summary><c>payable</c>, <c>receivable</c> ou <c>both</c>.</summary>
    public string Direction { get; private set; }

    public string Name { get; private set; }

    public string Color { get; private set; }

    public bool Active { get; private set; }

    public string SystemKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
}

/// <summary>Conta onde o dinheiro entra e sai (caixa físico, banco/PIX, gateway).</summary>
public sealed class CashAccount : Entity<Guid>, ITenantOwned
{
    private CashAccount()
        : base(Guid.Empty)
    {
        Name = string.Empty;
        Type = string.Empty;
        SystemKey = string.Empty;
    }

    public CashAccount(TenantId tenantId, string name, string type, string systemKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Name = name;
        Type = type;
        Active = true;
        IncludeInProjection = true;
        SystemKey = systemKey;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Name { get; private set; }

    /// <summary><c>cash</c>, <c>bank</c>, <c>gateway</c> ou <c>other</c>.</summary>
    public string Type { get; private set; }

    public long OpeningBalance { get; private set; }

    public bool Active { get; private set; }

    public bool IncludeInProjection { get; private set; }

    public string SystemKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
}

/// <summary>O plano de contas e as contas que toda loja ganha (iguais às do Nest).</summary>
public static class FinanceDefaults
{
    public static readonly IReadOnlyList<(string Direction, string Name, string SystemKey)> Categories =
    [
        (FinanceDirection.Payable, "Compras e fornecedores", "purchases"),
        (FinanceDirection.Payable, "Despesas operacionais", "expenses"),
        (FinanceDirection.Receivable, "Vendas", "sales"),
        (FinanceDirection.Receivable, "Eventos", "events"),
        (FinanceDirection.Receivable, "Assinaturas", "subscriptions"),
    ];

    public static readonly IReadOnlyList<(string Name, string Type, string SystemKey)> Accounts =
    [
        ("Caixa físico", "cash", "cash"),
        ("Banco/Pix", "bank", "bank"),
        ("Mercado Pago", "gateway", "gateway"),
    ];
}

public static class FinanceErrors
{
    public static readonly Error InvalidSettlement = Invalid("Título inválido ou valor maior que o saldo.");
    public static readonly Error EntryNotFound = Error.NotFound("NOT_FOUND", "Título não encontrado.");
    public static readonly Error SettlementNotFound = Error.NotFound("NOT_FOUND", "Baixa não encontrada.");
    public static readonly Error SupplierNotFound = Error.NotFound("NOT_FOUND", "Fornecedor não encontrado.");

    public static Error Invalid(string message) => Error.Validation("VALIDATION_ERROR", message);
}
