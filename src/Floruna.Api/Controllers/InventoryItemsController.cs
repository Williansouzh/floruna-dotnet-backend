using System.Text.Json.Serialization;
using Floruna.Api.Security;
using Floruna.Application.Inventory;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Inventory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record CreateInventoryItemRequest(string? Code, string? Name, string? Type, string? Unit, bool? LotTracked, int? DefaultShelfLifeDays, bool? IsActive);

/// <summary>PATCH parcial. <c>defaultShelfLifeDays: null</c> explícito limpa a vida útil; ausente mantém (por isso o setter marca a presença).</summary>
public sealed class UpdateInventoryItemRequest
{
    private int? _defaultShelfLifeDays;

    public string? Code { get; init; }

    public string? Name { get; init; }

    public string? Type { get; init; }

    public string? Unit { get; init; }

    public bool? LotTracked { get; init; }

    public int? DefaultShelfLifeDays
    {
        get => _defaultShelfLifeDays;
        init
        {
            _defaultShelfLifeDays = value;
            ShelfLifeProvided = true;
        }
    }

    public bool? IsActive { get; init; }

    [JsonIgnore]
    public bool ShelfLifeProvided { get; private set; }

    internal InventoryItemPatch ToPatch() => new(Code, Name, Type, Unit, LotTracked, ShelfLifeProvided, DefaultShelfLifeDays, IsActive);
}

public sealed record LinkVariantInventoryRequest(string? InventoryItemId);

/// <summary>Itens de inventário (<c>/inventory-items</c>), mesmo contrato do <c>InventoryController</c> do Nest. Só administradores.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/inventory-items")]
[Authorize(Roles = Roles.Admins)]
public sealed class InventoryItemsController(ISender sender) : ApiController
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? search, [FromQuery] string? type, [FromQuery] string? unit, [FromQuery] string? onlyActive, [FromQuery] PageParameters query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListInventoryItemsQuery(search, type, unit, onlyActive, query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateInventoryItemRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(
            await sender.Send(new CreateInventoryItemCommand(body.Code, body.Name, body.Type, body.Unit, body.LotTracked, body.DefaultShelfLifeDays, body.IsActive), cancellationToken),
            r => StatusCode(StatusCodes.Status201Created, r));
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> Update(string id, UpdateInventoryItemRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateInventoryItemCommand(id, body.ToPatch()), cancellationToken), Ok);
    }

    /// <summary>Saldo do item e o que o razão sustenta (diagnóstico).</summary>
    [HttpGet("{id}/balance")]
    public async Task<IActionResult> Balance(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetInventoryBalanceQuery(id), cancellationToken), Ok);

    [HttpGet("variants/{variantId}/link")]
    public async Task<IActionResult> GetLink(string variantId, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetVariantInventoryLinkQuery(variantId), cancellationToken), Ok);

    [HttpPut("variants/{variantId}/link")]
    public async Task<IActionResult> Link(string variantId, LinkVariantInventoryRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new LinkVariantInventoryCommand(variantId, body.InventoryItemId), cancellationToken), Ok);
    }
}

/// <summary>Cutover da fonte de verdade do estoque (<c>/inventory-source</c>). A troca é por loja e reversível.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/inventory-source")]
[Authorize(Roles = Roles.Admins)]
[RequiresCapability(Capabilities.InventoryManage)]
public sealed class InventorySourceController(ISender sender) : ApiController
{
    [HttpGet]
    public async Task<IActionResult> Readiness(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetInventorySourceQuery(), cancellationToken), Ok);

    [HttpGet("availability")]
    public async Task<IActionResult> Availability([FromQuery] string? productIds, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetInventoryAvailabilityQuery(productIds), cancellationToken), Ok);

    [HttpPut]
    public async Task<IActionResult> Switch(SwitchInventorySourceRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new SwitchInventorySourceCommand(body.Source, CurrentUserId.ToString()), cancellationToken), Ok);
    }
}

public sealed record SwitchInventorySourceRequest(string? Source);
