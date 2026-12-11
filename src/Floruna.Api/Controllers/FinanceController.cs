using System.Security.Claims;
using Floruna.Api.Security;
using Floruna.Application.Finance;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record CreateFinancialEntryRequest(
    string? Direction, string? Description, string? CounterpartType, string? CounterpartId, string? CounterpartName, string? CategoryId,
    string? DueDate, string? CompetenceDate, long? Amount, string? Notes);

public sealed record SettleFinancialEntryRequest(long? Amount, string? OccurredAt, string? CashAccountId, string? PaymentMethod, string? Note);

public sealed record ReverseSettlementRequest(string? Reason);

public sealed record CancelFinancialEntryRequest(string? Reason);

public sealed record CreateSupplierRequest(
    string? Name, string? TradeName, string? Document, string? Email, string? Phone, string? ContactName, string? Address, string? PaymentTerms, string? Notes);

public sealed record PurchaseItemRequest(string? ProductId, int? Quantity, long? UnitCost, string? ExpiresAt);

public sealed record PurchaseInstallmentRequest(string? DueDate, long? Amount);

public sealed record CreatePurchaseRequest(
    string? SupplierId, IReadOnlyList<PurchaseItemRequest>? Items, long? FreightAmount, long? DiscountAmount, string? ExpectedAt,
    IReadOnlyList<PurchaseInstallmentRequest>? PaymentPlan, string? Notes);

public sealed record ReceivePurchaseItemRequest(string? ProductId, int? Quantity, string? ExpiresAt, long? UnitCost);

public sealed record ReceivePurchaseRequest(IReadOnlyList<ReceivePurchaseItemRequest>? Items, string? IdempotencyKey, string? Notes);

/// <summary>
/// Financeiro da loja: contas a pagar/receber, baixas, fornecedores e compras. Como no Nest, todo POST
/// responde 201 (inclusive baixa, estorno, cancelamento e recebimento).
/// </summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/finance")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Finance)]
public sealed class FinanceController(ISender sender) : ApiController
{
    /// <summary>Plano de contas e contas (caixa, banco, gateway); cria os padrões na primeira leitura.</summary>
    [HttpGet("configuration")]
    public async Task<IActionResult> Configuration(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFinanceConfigurationQuery(), cancellationToken), Ok);

    /// <summary>Saldos em aberto por direção/estado, realizado no mês, previsto em 30 dias e contas.</summary>
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFinanceDashboardQuery(), cancellationToken), Ok);

    /// <summary>Fluxo de caixa por dia de vencimento (padrão: mês corrente + 2).</summary>
    [HttpGet("cash-flow")]
    public async Task<IActionResult> CashFlow([FromQuery] string? from, [FromQuery] string? to, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCashFlowQuery(from, to), cancellationToken), Ok);

    [HttpGet("entries")]
    public async Task<IActionResult> Entries([FromQuery] string? direction, [FromQuery] string? status, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListFinancialEntriesQuery(direction, status), cancellationToken), Ok);

    [HttpPost("entries")]
    public async Task<IActionResult> CreateEntry(CreateFinancialEntryRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateFinancialEntryCommand(
            body.Direction, body.Description, body.CounterpartType, body.CounterpartId, body.CounterpartName, body.CategoryId, body.DueDate,
            body.CompetenceDate, body.Amount ?? 0, body.Notes, ActorName()), cancellationToken), Status201);
    }

    [HttpPost("entries/{id:guid}/settlements")]
    public async Task<IActionResult> Settle(Guid id, SettleFinancialEntryRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new SettleFinancialEntryCommand(
            id, body.Amount ?? 0, body.OccurredAt, body.CashAccountId, body.PaymentMethod, body.Note, ActorName()), cancellationToken), Status201);
    }

    [HttpPost("settlements/{id:guid}/reverse")]
    public async Task<IActionResult> Reverse(Guid id, ReverseSettlementRequest? body, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ReverseSettlementCommand(id, body?.Reason, ActorName()), cancellationToken), Status201);

    [HttpPost("entries/{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, CancelFinancialEntryRequest? body, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new CancelFinancialEntryCommand(id, body?.Reason), cancellationToken), Status201);

    [HttpGet("suppliers")]
    public async Task<IActionResult> Suppliers(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListSuppliersQuery(), cancellationToken), Ok);

    [HttpPost("suppliers")]
    public async Task<IActionResult> CreateSupplier(CreateSupplierRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateSupplierCommand(
            body.Name, body.TradeName, body.Document, body.Email, body.Phone, body.ContactName, body.Address, body.PaymentTerms, body.Notes), cancellationToken), Status201);
    }

    [HttpPost("suppliers/{id:guid}/archive")]
    public async Task<IActionResult> ArchiveSupplier(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ArchiveSupplierCommand(id), cancellationToken), Status201);

    [HttpGet("purchases")]
    public async Task<IActionResult> Purchases(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListPurchasesQuery(), cancellationToken), Ok);

    /// <summary>O que comprar agora: produtos no limite de alerta, com a quantidade para cobrir 7 dias.</summary>
    [HttpGet("purchases/suggestions")]
    public async Task<IActionResult> PurchaseSuggestions(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPurchaseSuggestionsQuery(), cancellationToken), Ok);

    /// <summary>Conferências de uma compra (id malformado devolve lista vazia, como no Nest).</summary>
    [HttpGet("purchases/{id}/receipts")]
    public async Task<IActionResult> PurchaseReceipts(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListPurchaseReceiptsQuery(Guid.TryParse(id, out var parsed) ? parsed : null), cancellationToken), Ok);

    [HttpPost("purchases")]
    public async Task<IActionResult> CreatePurchase(CreatePurchaseRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreatePurchaseCommand(
            body.SupplierId,
            body.Items?.Select(i => new PurchaseItemInput(i.ProductId, i.Quantity ?? 0, i.UnitCost ?? -1, i.ExpiresAt)).ToList(),
            body.FreightAmount, body.DiscountAmount, body.ExpectedAt,
            body.PaymentPlan?.Select(p => new PurchaseInstallmentInput(p.DueDate, p.Amount ?? 0)).ToList(),
            body.Notes, ActorName()), cancellationToken), Status201);
    }

    /// <summary>Envia a compra ao fornecedor e gera as contas a pagar (uma por parcela).</summary>
    [HttpPost("purchases/{id:guid}/order")]
    public async Task<IActionResult> OrderPurchase(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new OrderPurchaseCommand(id), cancellationToken), Status201);

    /// <summary>Recebe o que chegou (total ou parcial) e dá entrada no estoque. <c>idempotencyKey</c> é obrigatória.</summary>
    [HttpPost("purchases/{id:guid}/receive")]
    public async Task<IActionResult> ReceivePurchase(Guid id, ReceivePurchaseRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ReceivePurchaseCommand(
            id,
            body.Items?.Select(i => new ReceivePurchaseItemInput(i.ProductId, i.Quantity ?? 0, i.ExpiresAt, i.UnitCost)).ToList(),
            body.IdempotencyKey, body.Notes, ActorName()), cancellationToken), Status201);
    }

    private ObjectResult Status201(object value) => StatusCode(StatusCodes.Status201Created, value);

    private string ActorName() => User.FindFirstValue("name") ?? string.Empty;
}
