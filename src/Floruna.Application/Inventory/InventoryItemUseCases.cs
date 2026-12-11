using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Catalog;
using Floruna.Domain.Inventory;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Inventory;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record InventoryItemResponse(
    string Id, string Code, string Name, string Type, string Unit, bool LotTracked, int? DefaultShelfLifeDays, bool IsActive, string CreatedAt, string UpdatedAt)
{
    public static InventoryItemResponse From(InventoryItem i)
    {
        ArgumentNullException.ThrowIfNull(i);
        return new(i.Id.ToString(), i.Code, i.Name, i.Type, i.Unit, i.LotTracked, i.DefaultShelfLifeDays, i.IsActive,
            CatalogMapping.Iso(i.CreatedAt), CatalogMapping.Iso(i.UpdatedAt));
    }
}

public sealed record InventoryItemPage(IReadOnlyList<InventoryItemResponse> InventoryItems, int Total, int Page, int Limit, int Pages);

public sealed record InventoryItemEnvelope(InventoryItemResponse InventoryItem);

public sealed record VariantInventoryLinkResponse(string Id, string ProductId, string VariantId, string InventoryItemId, bool IsActive, string CreatedAt, string UpdatedAt)
{
    public static VariantInventoryLinkResponse From(VariantInventoryLink l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return new(l.Id.ToString(), l.ProductId.ToString(), l.VariantId, l.InventoryItemId.ToString(), l.IsActive, CatalogMapping.Iso(l.CreatedAt), CatalogMapping.Iso(l.UpdatedAt));
    }
}

/// <summary><c>variantInventoryLink</c> é null quando a variação ainda não tem vínculo (como no Nest).</summary>
public sealed record VariantInventoryLinkEnvelope(VariantInventoryLinkResponse? VariantInventoryLink);

/// <summary>Linha do saldo diagnosticado (<c>stockBalance</c>). No .NET o saldo é a soma dos lotes: não há local nem versão de projeção.</summary>
public sealed record InventoryBalanceResponse(
    string Id, string InventoryItemId, string? LocationId, int OnHand, int Reserved, int Available, int Version, string? LastMovementAt, string CreatedAt, string UpdatedAt);

public sealed record InventoryBalanceDiagnosis(InventoryBalanceResponse StockBalance, int LedgerOnHand, int Divergence);

/// <summary>Regras de entrada compartilhadas entre criar e alterar (mesmos limites do DTO do Nest).</summary>
internal static partial class InventoryItemRules
{
    public static bool ValidCode(string? code) => code is { Length: >= 1 and <= 40 } && CodePattern().IsMatch(code);

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex CodePattern();

    public static bool ValidName(string? name) => name is { Length: >= 2 and <= 120 };

    public static bool ValidType(string? type) => type is InventoryItemTypes.Material or InventoryItemTypes.FinishedGood;

    public static bool ValidUnit(string? unit) => unit is not null && InventoryItemTypes.Units.Contains(unit);

    public static Guid? ParseId(string? id) => Guid.TryParse(id, out var parsed) ? parsed : null;
}

public sealed record ListInventoryItemsQuery(string? Search, string? Type, string? Unit, string? OnlyActive, int Page, int Limit) : IQuery<InventoryItemPage>;

public sealed record CreateInventoryItemCommand(
    string? Code, string? Name, string? Type, string? Unit, bool? LotTracked, int? DefaultShelfLifeDays, bool? IsActive) : ICommand<InventoryItemEnvelope>;

public sealed record UpdateInventoryItemCommand(string Id, InventoryItemPatch Patch) : ICommand<InventoryItemEnvelope>;

public sealed record GetVariantInventoryLinkQuery(string VariantId) : IQuery<VariantInventoryLinkEnvelope>;

public sealed record LinkVariantInventoryCommand(string VariantId, string? InventoryItemId) : ICommand<VariantInventoryLinkEnvelope>;

public sealed record GetInventoryBalanceQuery(string Id) : IQuery<InventoryBalanceDiagnosis>;

internal sealed class ListInventoryItemsValidator : AbstractValidator<ListInventoryItemsQuery>
{
    public ListInventoryItemsValidator()
    {
        RuleFor(x => x.Type).Must(InventoryItemRules.ValidType).When(x => x.Type is not null).WithMessage("type deve ser um de: material, finished_good");
        RuleFor(x => x.Unit).Must(InventoryItemRules.ValidUnit).When(x => x.Unit is not null)
            .WithMessage("unit deve ser um de: " + string.Join(", ", InventoryItemTypes.Units));
        RuleFor(x => x.OnlyActive).Must(v => v is "true" or "false").When(x => x.OnlyActive is not null).WithMessage("onlyActive deve ser true ou false");
    }
}

internal sealed class CreateInventoryItemValidator : AbstractValidator<CreateInventoryItemCommand>
{
    public CreateInventoryItemValidator()
    {
        RuleFor(x => x.Code).NotNull().Must(InventoryItemRules.ValidCode).WithMessage("Código de inventário inválido.");
        RuleFor(x => x.Name).NotNull().Must(InventoryItemRules.ValidName).WithMessage("name deve ter entre 2 e 120 caracteres");
        RuleFor(x => x.Type).NotNull().Must(InventoryItemRules.ValidType).WithMessage("type deve ser um de: material, finished_good");
        RuleFor(x => x.Unit).NotNull().Must(InventoryItemRules.ValidUnit).WithMessage("unit deve ser um de: " + string.Join(", ", InventoryItemTypes.Units));
        RuleFor(x => x.DefaultShelfLifeDays).InclusiveBetween(0, 3650).When(x => x.DefaultShelfLifeDays is not null);
    }
}

internal sealed class UpdateInventoryItemValidator : AbstractValidator<UpdateInventoryItemCommand>
{
    public UpdateInventoryItemValidator()
    {
        RuleFor(x => x.Patch.Code).Must(InventoryItemRules.ValidCode).When(x => x.Patch.Code is not null).WithMessage("Código de inventário inválido.");
        RuleFor(x => x.Patch.Name).Must(InventoryItemRules.ValidName).When(x => x.Patch.Name is not null).WithMessage("name deve ter entre 2 e 120 caracteres");
        RuleFor(x => x.Patch.Type).Must(InventoryItemRules.ValidType).When(x => x.Patch.Type is not null).WithMessage("type deve ser um de: material, finished_good");
        RuleFor(x => x.Patch.Unit).Must(InventoryItemRules.ValidUnit).When(x => x.Patch.Unit is not null)
            .WithMessage("unit deve ser um de: " + string.Join(", ", InventoryItemTypes.Units));
        RuleFor(x => x.Patch.DefaultShelfLifeDays).InclusiveBetween(0, 3650).When(x => x.Patch.DefaultShelfLifeDays is not null);
    }
}

internal sealed class LinkVariantInventoryValidator : AbstractValidator<LinkVariantInventoryCommand>
{
    public LinkVariantInventoryValidator() =>
        RuleFor(x => x.InventoryItemId).NotNull().Must(v => InventoryItemRules.ParseId(v) is not null).WithMessage("inventoryItemId deve ser um ID válido.");
}

internal sealed class InventoryItemHandlers(IInventoryItemRepository items, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<ListInventoryItemsQuery, InventoryItemPage>,
      ICommandHandler<CreateInventoryItemCommand, InventoryItemEnvelope>,
      ICommandHandler<UpdateInventoryItemCommand, InventoryItemEnvelope>,
      IQueryHandler<GetVariantInventoryLinkQuery, VariantInventoryLinkEnvelope>,
      ICommandHandler<LinkVariantInventoryCommand, VariantInventoryLinkEnvelope>,
      IQueryHandler<GetInventoryBalanceQuery, InventoryBalanceDiagnosis>
{
    public async Task<Result<InventoryItemPage>> Handle(ListInventoryItemsQuery request, CancellationToken cancellationToken)
    {
        var (list, total) = await items.ListAsync(request.Search, request.Type, request.Unit, request.OnlyActive == "true", request.Page, request.Limit, cancellationToken);
        return new InventoryItemPage([.. list.Select(InventoryItemResponse.From)], total, request.Page, request.Limit, (int)Math.Ceiling(total / (double)request.Limit));
    }

    public async Task<Result<InventoryItemEnvelope>> Handle(CreateInventoryItemCommand request, CancellationToken cancellationToken)
    {
        var item = InventoryItem.Create(
            tenantContext.RequiredTenantId, request.Code!, request.Name!, request.Type!, request.Unit!, clock.GetUtcNow(),
            request.LotTracked ?? true, request.DefaultShelfLifeDays, request.IsActive ?? true);
        if (item.IsFailure)
        {
            return item.Error;
        }

        if (await items.CodeExistsAsync(item.Value.Code, null, cancellationToken))
        {
            return InventoryItemErrors.DuplicateCode;
        }

        items.Add(item.Value);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return InventoryItemErrors.DuplicateCode; // corrida: o índice único (loja, código) decidiu
        }

        return new InventoryItemEnvelope(InventoryItemResponse.From(item.Value));
    }

    public async Task<Result<InventoryItemEnvelope>> Handle(UpdateInventoryItemCommand request, CancellationToken cancellationToken)
    {
        if (InventoryItemRules.ParseId(request.Id) is not { } id)
        {
            return InventoryItemErrors.NotFound;
        }

        var item = await items.GetTrackedAsync(id, cancellationToken);
        if (item is null)
        {
            return InventoryItemErrors.NotFound;
        }

        if (request.Patch.Code is { } code && code.Trim().ToUpperInvariant() != item.Code
            && await items.CodeExistsAsync(code.Trim().ToUpperInvariant(), id, cancellationToken))
        {
            return InventoryItemErrors.DuplicateCode;
        }

        var changed = item.Update(request.Patch, await items.CountActiveLinksAsync(id, cancellationToken), clock.GetUtcNow());
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        if (changed.Value)
        {
            try
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (UniqueConstraintViolationException)
            {
                return InventoryItemErrors.DuplicateCode;
            }
        }

        return new InventoryItemEnvelope(InventoryItemResponse.From(item));
    }

    public async Task<Result<VariantInventoryLinkEnvelope>> Handle(GetVariantInventoryLinkQuery request, CancellationToken cancellationToken)
    {
        var link = VariantId.IsValid(request.VariantId) ? await items.GetLinkAsync(request.VariantId, cancellationToken) : null;
        return new VariantInventoryLinkEnvelope(link is null ? null : VariantInventoryLinkResponse.From(link));
    }

    public async Task<Result<VariantInventoryLinkEnvelope>> Handle(LinkVariantInventoryCommand request, CancellationToken cancellationToken)
    {
        var productId = VariantId.IsValid(request.VariantId) ? await items.FindProductOfVariantAsync(request.VariantId, cancellationToken) : null;
        if (productId is null)
        {
            return CatalogErrors.VariantNotFound;
        }

        var itemId = InventoryItemRules.ParseId(request.InventoryItemId)!.Value;
        var item = await items.GetAsync(itemId, cancellationToken);
        if (item is null)
        {
            return InventoryItemErrors.NotFound;
        }

        if (!item.IsActive)
        {
            return InventoryItemErrors.LinkItemDisabled;
        }

        if (item.Type != InventoryItemTypes.FinishedGood)
        {
            return InventoryItemErrors.LinkNeedsFinishedGood;
        }

        var now = clock.GetUtcNow();
        var existing = await items.GetTrackedLinkAsync(request.VariantId, cancellationToken);
        if (existing is not null && existing.Points(itemId))
        {
            return new VariantInventoryLinkEnvelope(VariantInventoryLinkResponse.From(existing));
        }

        var link = existing;
        if (link is null)
        {
            link = VariantInventoryLink.Create(tenantContext.RequiredTenantId, productId.Value, request.VariantId, itemId, now);
            items.Add(link);
        }
        else
        {
            link.Relink(productId.Value, itemId, now);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // Corrida: outro PUT criou o vínculo da variação primeiro; devolve o que ficou valendo.
            var raced = await items.GetLinkAsync(request.VariantId, cancellationToken);
            return new VariantInventoryLinkEnvelope(raced is null ? null : VariantInventoryLinkResponse.From(raced));
        }

        return new VariantInventoryLinkEnvelope(VariantInventoryLinkResponse.From(link));
    }

    public async Task<Result<InventoryBalanceDiagnosis>> Handle(GetInventoryBalanceQuery request, CancellationToken cancellationToken)
    {
        if (InventoryItemRules.ParseId(request.Id) is not { } id || await items.GetAsync(id, cancellationToken) is not { } item)
        {
            return InventoryItemErrors.NotFound;
        }

        var balance = await items.BalanceAsync(id, cancellationToken);
        var response = new InventoryBalanceResponse(
            item.Id.ToString(), item.Id.ToString(), null, balance.OnHand, balance.Reserved, balance.OnHand - balance.Reserved, 0,
            balance.LastMovementAt is { } at ? CatalogMapping.Iso(at) : null, CatalogMapping.Iso(item.CreatedAt), CatalogMapping.Iso(item.UpdatedAt));

        // O saldo É a soma dos lotes (D-012): não existe projeção separada para divergir, então razão = saldo.
        return new InventoryBalanceDiagnosis(response, balance.OnHand, 0);
    }
}
