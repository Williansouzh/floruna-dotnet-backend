using Floruna.SharedKernel;

namespace Floruna.Domain.Finance;

/// <summary>Fornecedor da loja. Arquivar tira das listas de compra, mas preserva o histórico.</summary>
public sealed class Supplier : Entity<Guid>, ITenantOwned
{
    private Supplier()
        : base(Guid.Empty)
    {
        Name = TradeName = Document = Email = Phone = ContactName = Address = PaymentTerms = Notes = string.Empty;
    }

    private Supplier(TenantId tenantId, SupplierData data, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Name = data.Name.Trim();
        TradeName = data.TradeName.Trim();
        // Documento só com dígitos: é ele que identifica o fornecedor (único por loja quando informado).
        Document = new string([.. data.Document.Where(char.IsAsciiDigit)]);
        Email = data.Email.Trim().ToLowerInvariant();
        Phone = data.Phone;
        ContactName = data.ContactName;
        Address = data.Address;
        PaymentTerms = data.PaymentTerms;
        Notes = data.Notes;
        Active = true;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Name { get; private set; }

    public string TradeName { get; private set; }

    public string Document { get; private set; }

    public string Email { get; private set; }

    public string Phone { get; private set; }

    public string ContactName { get; private set; }

    public string Address { get; private set; }

    public string PaymentTerms { get; private set; }

    public string Notes { get; private set; }

    public bool Active { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<Supplier> Create(TenantId tenantId, SupplierData data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(data);
        return string.IsNullOrWhiteSpace(data.Name) || data.Name.Length > 120
            ? FinanceErrors.Invalid("Informe o nome do fornecedor (até 120 caracteres).")
            : new Supplier(tenantId, data, now);
    }

    public void Archive(DateTimeOffset now)
    {
        Active = false;
        UpdatedAt = now;
    }
}

public sealed record SupplierData(
    string Name, string TradeName, string Document, string Email, string Phone, string ContactName, string Address, string PaymentTerms, string Notes);

public static class PurchaseOrderStatus
{
    public const string Draft = "draft";
    public const string Ordered = "ordered";
    public const string PartiallyReceived = "partially_received";
    public const string Received = "received";
    public const string Canceled = "canceled";
}

public sealed record PurchaseItem(Guid ProductId, string ProductName, int OrderedQuantity, int ReceivedQuantity, long UnitCost, DateTimeOffset? ExpiresAt);

public sealed record PurchaseInstallment(int Installment, DateTimeOffset DueDate, long Amount);

/// <summary>
/// Pedido de compra a um fornecedor: rascunho → enviado (gera as contas a pagar, uma por parcela) →
/// recebido aos poucos. O recebido é DERIVADO das conferências (<see cref="GoodsReceipt"/>), nunca somado à mão.
/// </summary>
public sealed class PurchaseOrder : AggregateRoot<Guid>, ITenantOwned
{
    private readonly List<PurchaseItem> _items = [];
    private readonly List<PurchaseInstallment> _paymentPlan = [];
    private readonly List<Guid> _payableEntryIds = [];

    private PurchaseOrder()
        : base(Guid.Empty)
    {
        Number = SupplierName = Status = Notes = CreatedBy = string.Empty;
    }

    private PurchaseOrder(TenantId tenantId, string number, Supplier supplier, IEnumerable<PurchaseItem> items, long freight, long discount, long total,
        IEnumerable<PurchaseInstallment> plan, DateTimeOffset? expectedAt, string notes, string createdBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Number = number;
        SupplierId = supplier.Id;
        SupplierName = supplier.Name;
        Status = PurchaseOrderStatus.Draft;
        ExpectedAt = expectedAt;
        _items.AddRange(items);
        FreightAmount = freight;
        DiscountAmount = discount;
        Total = total;
        _paymentPlan.AddRange(plan);
        Notes = notes;
        CreatedBy = createdBy;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Number { get; private set; }

    public Guid SupplierId { get; private set; }

    public string SupplierName { get; private set; }

    public string Status { get; private set; }

    public DateTimeOffset? OrderedAt { get; private set; }

    public DateTimeOffset? ExpectedAt { get; private set; }

    public IReadOnlyList<PurchaseItem> Items => _items.AsReadOnly();

    public long FreightAmount { get; private set; }

    public long DiscountAmount { get; private set; }

    public long Total { get; private set; }

    public IReadOnlyList<PurchaseInstallment> PaymentPlan => _paymentPlan.AsReadOnly();

    public IReadOnlyList<Guid> PayableEntryIds => _payableEntryIds.AsReadOnly();

    public string Notes { get; private set; }

    public string CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <param name="plan">Parcelas (vencimento, valor) na ordem informada; devem somar o total.</param>
    public static Result<PurchaseOrder> Create(
        TenantId tenantId, string number, Supplier supplier, IReadOnlyList<PurchaseItem> items, long freight, long discount,
        IReadOnlyList<(DateTimeOffset DueDate, long Amount)> plan, DateTimeOffset? expectedAt, string notes, string createdBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(supplier);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(plan);
        if (!supplier.Active)
        {
            return FinanceErrors.Invalid("Fornecedor inválido.");
        }

        var total = items.Sum(i => i.OrderedQuantity * i.UnitCost) + freight - discount;
        if (total <= 0 || plan.Sum(p => p.Amount) != total)
        {
            return FinanceErrors.Invalid("As parcelas devem somar o total da compra.");
        }

        return new PurchaseOrder(tenantId, number, supplier, items, freight, discount, total,
            plan.Select((p, index) => new PurchaseInstallment(index + 1, p.DueDate, p.Amount)), expectedAt, notes, createdBy, now);
    }

    /// <summary>Envia ao fornecedor. As contas a pagar são criadas pelo chamador (uma por parcela, chave idempotente).</summary>
    public Result MarkOrdered(IEnumerable<Guid> payableEntryIds, DateTimeOffset now)
    {
        if (Status != PurchaseOrderStatus.Draft)
        {
            return FinanceErrors.Invalid("Compra não está em rascunho.");
        }

        Status = PurchaseOrderStatus.Ordered;
        OrderedAt = now;
        _payableEntryIds.Clear();
        _payableEntryIds.AddRange(payableEntryIds);
        UpdatedAt = now;
        return Result.Success();
    }

    public bool CanReceive => Status is PurchaseOrderStatus.Ordered or PurchaseOrderStatus.PartiallyReceived;

    /// <summary>Confere se o que chegou cabe no que foi comprado e devolve as linhas da conferência.</summary>
    public Result<IReadOnlyList<GoodsReceiptLine>> PlanReceipt(IReadOnlyList<(Guid ProductId, int Quantity, long? UnitCost, DateTimeOffset? ExpiresAt)> received)
    {
        ArgumentNullException.ThrowIfNull(received);
        if (!CanReceive)
        {
            return FinanceErrors.Invalid("Compra não pode ser recebida.");
        }

        if (received.Count == 0)
        {
            return FinanceErrors.Invalid("Informe o que chegou.");
        }

        var lines = new List<GoodsReceiptLine>();
        foreach (var line in received)
        {
            var item = _items.FirstOrDefault(i => i.ProductId == line.ProductId);
            var alreadyPlanned = lines.Where(l => l.ProductId == line.ProductId).Sum(l => l.Quantity);
            if (item is null || line.Quantity < 1 || item.ReceivedQuantity + alreadyPlanned + line.Quantity > item.OrderedQuantity)
            {
                return FinanceErrors.Invalid("Quantidade recebida excede a compra.");
            }

            // O que chegou vale mais do que o combinado: é ele que vira custo.
            lines.Add(new GoodsReceiptLine(item.ProductId, item.ProductName, line.Quantity, line.UnitCost ?? item.UnitCost,
                line.ExpiresAt ?? item.ExpiresAt, GoodsReceiptLine.Applied, null));
        }

        return lines;
    }

    /// <summary>Recalcula o recebido a partir de TODAS as conferências e o estado da compra.</summary>
    public void ApplyReceipts(IReadOnlyDictionary<Guid, int> receivedByProduct, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(receivedByProduct);
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            _items[i] = item with { ReceivedQuantity = Math.Min(receivedByProduct.GetValueOrDefault(item.ProductId), item.OrderedQuantity) };
        }

        Status = _items.All(i => i.ReceivedQuantity == i.OrderedQuantity) ? PurchaseOrderStatus.Received : PurchaseOrderStatus.PartiallyReceived;
        UpdatedAt = now;
    }
}

public sealed record GoodsReceiptLine(Guid ProductId, string ProductName, int Quantity, long UnitCost, DateTimeOffset? ExpiresAt, string State, Guid? MovementId)
{
    public const string Claimed = "claimed";
    public const string Applied = "applied";
}

/// <summary>
/// Conferência de mercadoria (fato registrado). A chave de idempotência é única por loja: um segundo
/// clique em "receber" devolve a mesma conferência em vez de dar entrada no estoque de novo.
/// </summary>
public sealed class GoodsReceipt : Entity<Guid>, ITenantOwned
{
    private readonly List<GoodsReceiptLine> _lines = [];

    private GoodsReceipt()
        : base(Guid.Empty)
    {
        Notes = ReceivedBy = IdempotencyKey = string.Empty;
    }

    public GoodsReceipt(TenantId tenantId, Guid purchaseOrderId, IEnumerable<GoodsReceiptLine> lines, string notes, string receivedBy, string idempotencyKey, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        PurchaseOrderId = purchaseOrderId;
        _lines.AddRange(lines);
        Notes = notes.Length > 300 ? notes[..300] : notes;
        ReceivedBy = receivedBy.Length > 120 ? receivedBy[..120] : receivedBy;
        IdempotencyKey = idempotencyKey;
        ReceivedAt = now;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid PurchaseOrderId { get; private set; }

    public IReadOnlyList<GoodsReceiptLine> Lines => _lines.AsReadOnly();

    public string Notes { get; private set; }

    public string ReceivedBy { get; private set; }

    public DateTimeOffset ReceivedAt { get; private set; }

    public string IdempotencyKey { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
}
