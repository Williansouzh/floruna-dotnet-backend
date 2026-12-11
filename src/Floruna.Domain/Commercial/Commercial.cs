using Floruna.SharedKernel;

namespace Floruna.Domain.Commercial;

public static class SubscriptionFrequency
{
    public static readonly IReadOnlyDictionary<string, int> CycleDays = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["weekly"] = 7,
        ["biweekly"] = 14,
        ["monthly"] = 30,
    };
}

/// <summary>Plano do Clube das Flores (assinatura recorrente de entregas).</summary>
public sealed class FlowerSubscriptionPlan : Entity<Guid>, ITenantOwned
{
    private readonly List<string> _productIds = [];

    private FlowerSubscriptionPlan()
        : base(Guid.Empty)
    {
        Name = Description = Frequency = string.Empty;
    }

    private FlowerSubscriptionPlan(TenantId tenantId, string name, string description, long price, string frequency, IEnumerable<string> productIds, bool active, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Name = name.Trim();
        Description = description;
        Price = price;
        Frequency = frequency;
        _productIds.AddRange(productIds);
        Active = active;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Name { get; private set; }

    public string Description { get; private set; }

    /// <summary>Preço por ciclo, em centavos.</summary>
    public long Price { get; private set; }

    /// <summary><c>weekly</c>, <c>biweekly</c> ou <c>monthly</c>.</summary>
    public string Frequency { get; private set; }

    public IReadOnlyList<string> ProductIds => _productIds.AsReadOnly();

    public bool Active { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<FlowerSubscriptionPlan> Create(TenantId tenantId, string name, string description, long price, string frequency, IEnumerable<string> productIds, bool active, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(name) || price < 1 || !SubscriptionFrequency.CycleDays.ContainsKey(frequency))
        {
            return Error.Validation("VALIDATION_ERROR", "Informe nome, preço (≥ 1 centavo) e frequência (weekly, biweekly ou monthly).");
        }

        return new FlowerSubscriptionPlan(tenantId, name, description, price, frequency, productIds, active, now);
    }
}

public static class FlowerSubscriptionStatus
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Canceled = "canceled";

    /// <summary>Estados que o painel pode atribuir.</summary>
    public static readonly IReadOnlyList<string> Settable = [Active, Paused, Canceled];
}

/// <summary>Assinante do clube. O preço é CONGELADO na adesão: reajuste do plano não retroage.</summary>
public sealed class FlowerSubscription : Entity<Guid>, ITenantOwned
{
    private FlowerSubscription()
        : base(Guid.Empty)
    {
        CustomerName = CustomerEmail = CustomerPhone = DeliveryAddress = Status = string.Empty;
    }

    private FlowerSubscription(TenantId tenantId, FlowerSubscriptionPlan plan, string name, string email, string phone, string address, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        PlanId = plan.Id;
        CustomerName = name.Trim();
        CustomerEmail = email.Trim().ToLowerInvariant();
        CustomerPhone = phone;
        DeliveryAddress = address;
        Status = FlowerSubscriptionStatus.Pending;
        PriceCents = plan.Price;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid PlanId { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerEmail { get; private set; }

    public string CustomerPhone { get; private set; }

    public string DeliveryAddress { get; private set; }

    public string Status { get; private set; }

    public DateTimeOffset? NextDeliveryAt { get; private set; }

    public long PriceCents { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? CanceledAt { get; private set; }

    public DateTimeOffset? PausedAt { get; private set; }

    public DateTimeOffset? LastCycleAt { get; private set; }

    /// <summary>Ciclos já gerados: a base do LTV por assinante.</summary>
    public int CyclesCount { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<FlowerSubscription> Subscribe(TenantId tenantId, FlowerSubscriptionPlan plan, string name, string email, string phone, string address, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return !plan.Active
            ? Error.Validation("VALIDATION_ERROR", "Plano de assinatura indisponível.")
            : new FlowerSubscription(tenantId, plan, name, email, phone, address, now);
    }

    /// <summary>Muda o estado e carimba a data (o <c>canceledAt</c> é o denominador do churn).</summary>
    /// <returns><c>true</c> na PRIMEIRA ativação: começa o relógio da recorrência (e o primeiro recebível).</returns>
    public Result<bool> SetStatus(string status, DateTimeOffset now)
    {
        if (!FlowerSubscriptionStatus.Settable.Contains(status))
        {
            return Error.Validation("VALIDATION_ERROR", "Status inválido.");
        }

        Status = status;
        UpdatedAt = now;
        switch (status)
        {
            case FlowerSubscriptionStatus.Canceled:
                CanceledAt = now;
                return false;
            case FlowerSubscriptionStatus.Paused:
                PausedAt = now;
                return false;
        }

        PausedAt = null;
        CanceledAt = null;
        if (StartedAt is not null)
        {
            return false; // retomada: mantém o ciclo, sem cobrar um extra
        }

        StartedAt = now;
        NextDeliveryAt ??= now;
        return true;
    }
}

public sealed record ProposalItem(string Description, int Quantity, long UnitPrice, long FrozenUnitCost);

public static class EventProposalStatus
{
    public static readonly IReadOnlyList<string> All = ["draft", "sent", "approved", "rejected", "completed"];
}

/// <summary>Proposta comercial de evento (casamento, corporativo). Aprovada, vira conta a receber.</summary>
public sealed class EventProposal : Entity<Guid>, ITenantOwned
{
    private readonly List<ProposalItem> _items = [];

    private EventProposal()
        : base(Guid.Empty)
    {
        Title = CustomerName = CustomerEmail = CustomerPhone = Venue = Status = Notes = string.Empty;
    }

    private EventProposal(TenantId tenantId, EventProposalData data, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Title = data.Title.Trim();
        CustomerName = data.CustomerName.Trim();
        CustomerEmail = data.CustomerEmail.Trim().ToLowerInvariant();
        CustomerPhone = data.CustomerPhone;
        EventDate = data.EventDate;
        Venue = data.Venue;
        _items.AddRange(data.Items);
        Discount = data.Discount;
        Status = "draft";
        Notes = data.Notes;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Title { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerEmail { get; private set; }

    public string CustomerPhone { get; private set; }

    public DateTimeOffset EventDate { get; private set; }

    public string Venue { get; private set; }

    public IReadOnlyList<ProposalItem> Items => _items.AsReadOnly();

    public long Discount { get; private set; }

    public string Status { get; private set; }

    public string Notes { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Itens × preço − desconto (centavos).</summary>
    public long Total => _items.Sum(i => i.Quantity * i.UnitPrice) - Discount;

    public static EventProposal Create(TenantId tenantId, EventProposalData data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new EventProposal(tenantId, data, now);
    }

    public Result SetStatus(string status, DateTimeOffset now)
    {
        if (!EventProposalStatus.All.Contains(status))
        {
            return Error.Validation("VALIDATION_ERROR", "Status inválido.");
        }

        Status = status;
        UpdatedAt = now;
        return Result.Success();
    }
}

public sealed record EventProposalData(
    string Title, string CustomerName, string CustomerEmail, string CustomerPhone, DateTimeOffset EventDate, string Venue,
    IReadOnlyList<ProposalItem> Items, long Discount, string Notes);
