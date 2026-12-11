using System.Text.Json.Serialization;
using Floruna.Application.Catalog;
using Floruna.Domain.Finance;

namespace Floruna.Application.Finance;

// Formato do Nest (documentos do Mongo com baseToJSON): id em vez de _id, sem tenantId; dinheiro em centavos.

public sealed record SupplierResponse(
    string Id, string Name, string TradeName, string Document, string Email, string Phone, string ContactName, string Address,
    string PaymentTerms, string Notes, bool Active, string CreatedAt, string UpdatedAt)
{
    public static SupplierResponse From(Supplier s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id.ToString(), s.Name, s.TradeName, s.Document, s.Email, s.Phone, s.ContactName, s.Address, s.PaymentTerms, s.Notes, s.Active,
            CatalogMapping.Iso(s.CreatedAt), CatalogMapping.Iso(s.UpdatedAt));
    }
}

public sealed record FinancialCategoryResponse(string Id, string Direction, string Name, string Color, bool Active, string SystemKey, string CreatedAt, string UpdatedAt)
{
    public static FinancialCategoryResponse From(FinancialCategory c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id.ToString(), c.Direction, c.Name, c.Color, c.Active, c.SystemKey, CatalogMapping.Iso(c.CreatedAt), CatalogMapping.Iso(c.UpdatedAt));
    }
}

public sealed record CashAccountResponse(
    string Id, string Name, string Type, long OpeningBalance, bool Active, bool IncludeInProjection, string SystemKey, string CreatedAt, string UpdatedAt)
{
    public static CashAccountResponse From(CashAccount a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return new(a.Id.ToString(), a.Name, a.Type, a.OpeningBalance, a.Active, a.IncludeInProjection, a.SystemKey,
            CatalogMapping.Iso(a.CreatedAt), CatalogMapping.Iso(a.UpdatedAt));
    }
}

public sealed record FinanceConfiguration(IReadOnlyList<FinancialCategoryResponse> Categories, IReadOnlyList<CashAccountResponse> Accounts);

public sealed record FinancialOriginResponse(string Type, string Id, int Installment, string SourceKey);

public sealed record FinancialEntryResponse(
    string Id, string Direction, string Description, string CounterpartType, string CounterpartId, string CounterpartName, string? CategoryId,
    string CompetenceDate, string IssueDate, string DueDate, long OriginalAmount, long DiscountAmount, long InterestAmount, long FineAmount,
    long NetAmount, long SettledAmount, long OpenAmount, string Status, FinancialOriginResponse Origin, string Notes, string CreatedBy,
    string? CanceledAt, string CancellationReason, string CreatedAt, string UpdatedAt)
{
    public static FinancialEntryResponse From(FinancialEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return new(e.Id.ToString(), e.Direction, e.Description, e.CounterpartType, e.CounterpartId, e.CounterpartName, e.CategoryId?.ToString(),
            CatalogMapping.Iso(e.CompetenceDate), CatalogMapping.Iso(e.IssueDate), CatalogMapping.Iso(e.DueDate), e.OriginalAmount, e.DiscountAmount,
            e.InterestAmount, e.FineAmount, e.NetAmount, e.SettledAmount, e.OpenAmount, e.Status,
            new FinancialOriginResponse(e.Origin.Type, e.Origin.Id, e.Origin.Installment, e.Origin.SourceKey), e.Notes, e.CreatedBy,
            e.CanceledAt is { } canceled ? CatalogMapping.Iso(canceled) : null, e.CancellationReason, CatalogMapping.Iso(e.CreatedAt), CatalogMapping.Iso(e.UpdatedAt));
    }
}

public sealed record FinancialSettlementResponse(
    string Id, string EntryId, string Type, long Amount, string OccurredAt, string CashAccountId, string PaymentMethod, string Provider,
    string ProviderReference, string CashSessionId, string SourceKey, string? ReversedSettlementId, string Note, string CreatedBy, string CreatedAt)
{
    public static FinancialSettlementResponse From(FinancialSettlement s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id.ToString(), s.EntryId.ToString(), s.Type, s.Amount, CatalogMapping.Iso(s.OccurredAt), s.CashAccountId.ToString(), s.PaymentMethod,
            s.Provider, s.ProviderReference, s.CashSessionId, s.SourceKey, s.ReversedSettlementId?.ToString(), s.Note, s.CreatedBy, CatalogMapping.Iso(s.CreatedAt));
    }
}

/// <summary>Linha de agregação no formato cru do <c>$group</c> do Mongo, que o painel lê (<c>_id</c> composto).</summary>
public sealed record DirectionStatusKey(string Direction, string Status);

public sealed record DashboardSummaryRow([property: JsonPropertyName("_id")] DirectionStatusKey Id, long Amount, long Count);

public sealed record DirectionAmountRow([property: JsonPropertyName("_id")] string Id, long Amount);

public sealed record FinanceDashboard(
    IReadOnlyList<DashboardSummaryRow> Summary, IReadOnlyList<DirectionAmountRow> RealizedThisMonth, IReadOnlyList<DirectionAmountRow> Projected30Days,
    IReadOnlyList<CashAccountResponse> Accounts);

public sealed record CashFlowKey(string Date, string Direction);

public sealed record CashFlowRow([property: JsonPropertyName("_id")] CashFlowKey Id, long Amount);

public sealed record PurchaseItemResponse(string ProductId, string ProductName, int OrderedQuantity, int ReceivedQuantity, long UnitCost, string? ExpiresAt);

public sealed record PurchaseInstallmentResponse(int Installment, string DueDate, long Amount);

public sealed record PurchaseOrderResponse(
    string Id, string Number, string SupplierId, string SupplierName, string Status, string? OrderedAt, string? ExpectedAt,
    IReadOnlyList<PurchaseItemResponse> Items, long FreightAmount, long DiscountAmount, long Total, IReadOnlyList<PurchaseInstallmentResponse> PaymentPlan,
    IReadOnlyList<string> PayableEntryIds, string Notes, string CreatedBy, string CreatedAt, string UpdatedAt)
{
    public static PurchaseOrderResponse From(PurchaseOrder p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.Number, p.SupplierId.ToString(), p.SupplierName, p.Status, Iso(p.OrderedAt), Iso(p.ExpectedAt),
            [.. p.Items.Select(i => new PurchaseItemResponse(i.ProductId.ToString(), i.ProductName, i.OrderedQuantity, i.ReceivedQuantity, i.UnitCost, Iso(i.ExpiresAt)))],
            p.FreightAmount, p.DiscountAmount, p.Total,
            [.. p.PaymentPlan.Select(i => new PurchaseInstallmentResponse(i.Installment, CatalogMapping.Iso(i.DueDate), i.Amount))],
            [.. p.PayableEntryIds.Select(id => id.ToString())], p.Notes, p.CreatedBy, CatalogMapping.Iso(p.CreatedAt), CatalogMapping.Iso(p.UpdatedAt));
    }

    internal static string? Iso(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

public sealed record GoodsReceiptLineResponse(string ProductId, string ProductName, int Quantity, long UnitCost, string? ExpiresAt, string State, string? MovementId);

public sealed record GoodsReceiptResponse(
    string Id, string PurchaseOrderId, IReadOnlyList<GoodsReceiptLineResponse> Lines, string Notes, string ReceivedBy, string ReceivedAt,
    string IdempotencyKey, string CreatedAt, string UpdatedAt)
{
    public static GoodsReceiptResponse From(GoodsReceipt r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new(r.Id.ToString(), r.PurchaseOrderId.ToString(),
            [.. r.Lines.Select(l => new GoodsReceiptLineResponse(l.ProductId.ToString(), l.ProductName, l.Quantity, l.UnitCost, PurchaseOrderResponse.Iso(l.ExpiresAt), l.State, l.MovementId?.ToString()))],
            r.Notes, r.ReceivedBy, CatalogMapping.Iso(r.ReceivedAt), r.IdempotencyKey, CatalogMapping.Iso(r.CreatedAt), CatalogMapping.Iso(r.UpdatedAt));
    }
}

public sealed record PurchaseSuggestion(string ProductId, string ProductName, int Stock, int LowStockThreshold, int SuggestedQuantity, long UnitCost);
