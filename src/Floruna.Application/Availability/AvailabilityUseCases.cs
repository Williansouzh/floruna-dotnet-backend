using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Availability;
using Floruna.Domain.Compositions;
using Floruna.Domain.Inventory;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Availability;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record MaterialShortageResponse(string InventoryItemId, decimal Needed, decimal Have);

public sealed record AvailabilityQuoteResponse(
    string Id, string ContractVersion, string VariantId, int Quantity, string TargetDate, string? CompositionVersionId, bool Available, int MaxQuantity,
    IReadOnlyList<MaterialShortageResponse> Shortages, IReadOnlyList<string> Reasons, string ExpiresAt, string CreatedAt, string UpdatedAt)
{
    public static AvailabilityQuoteResponse From(AvailabilityQuote q)
    {
        ArgumentNullException.ThrowIfNull(q);
        return new(q.Id.ToString(), q.ContractVersion, q.VariantId, q.Quantity, q.TargetDate, q.CompositionVersionId?.ToString(), q.Available, q.MaxQuantity,
            [.. q.Shortages.Select(s => new MaterialShortageResponse(s.InventoryItemId, s.Needed, s.Have))], q.Reasons,
            CatalogMapping.Iso(q.ExpiresAt), CatalogMapping.Iso(q.CreatedAt), CatalogMapping.Iso(q.UpdatedAt));
    }
}

public sealed record QuoteAvailabilityResult(AvailabilityQuoteResponse AvailabilityQuote);

/// <summary>Persistência e leitura de saldo da cotação.</summary>
public interface IAvailabilityStore
{
    void Add(AvailabilityQuote quote);

    /// <summary>
    /// Por item: saldo livre (lotes em estoque menos o separado na bancada) e quanto dos lotes ainda serve em
    /// <paramref name="targetEnd"/> (sem validade, ou validade igual ou posterior).
    /// </summary>
    Task<IReadOnlyList<MaterialSupply>> SupplyAsync(IReadOnlyCollection<Guid> inventoryItemIds, DateTimeOffset targetEnd, CancellationToken cancellationToken);
}

/// <summary>Cotação de disponibilidade material: pública e sem efeito sobre o estoque (nenhuma reserva é feita).</summary>
public sealed record QuoteAvailabilityCommand(string? VariantId, int? Quantity, string? TargetDate) : ICommand<QuoteAvailabilityResult>;

internal sealed class QuoteAvailabilityValidator : AbstractValidator<QuoteAvailabilityCommand>
{
    public QuoteAvailabilityValidator()
    {
        RuleFor(x => x.VariantId).NotEmpty().MaximumLength(40);
        RuleFor(x => x.Quantity).NotNull().InclusiveBetween(1, 999);
        RuleFor(x => x.TargetDate).NotEmpty().Matches(@"^\d{4}-\d{2}-\d{2}$").WithMessage("Use o formato AAAA-MM-DD.");
    }
}

internal sealed class QuoteAvailabilityHandler(
    ICompositionRepository compositions, IInventoryItemRepository inventory, IAvailabilityStore store, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<QuoteAvailabilityCommand, QuoteAvailabilityResult>
{
    public async Task<Result<QuoteAvailabilityResult>> Handle(QuoteAvailabilityCommand request, CancellationToken cancellationToken)
    {
        if (!DateOnly.TryParseExact(request.TargetDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return AvailabilityErrors.InvalidDate;
        }

        var variantId = request.VariantId!;
        var quantity = request.Quantity!.Value;

        var source = await RequirementsOfAsync(variantId, cancellationToken);
        if (source.IsFailure)
        {
            return Result.Failure<QuoteAvailabilityResult>(source.Error);
        }

        var (requirements, compositionVersionId) = source.Value;
        var targetEnd = new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 59, 59, 999), DateTimeKind.Utc));
        var supplies = await store.SupplyAsync([.. requirements.Select(r => r.InventoryItemId).Distinct()], targetEnd, cancellationToken);
        var result = AvailabilityEvaluator.Evaluate(requirements, supplies, quantity);

        var quote = AvailabilityQuote.Record(tenantContext.RequiredTenantId, variantId, quantity, request.TargetDate!, compositionVersionId, result, clock.GetUtcNow());
        store.Add(quote);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new QuoteAvailabilityResult(AvailabilityQuoteResponse.From(quote));
    }

    /// <summary>
    /// O que a variação exige por unidade. Composta usa a receita publicada; simples usa o item de estoque vinculado:
    /// nos dois casos a resposta é uma lista de materiais, e o avaliador não precisa saber a diferença.
    /// </summary>
    private async Task<Result<(IReadOnlyList<MaterialRequirement> Requirements, Guid? CompositionVersionId)>> RequirementsOfAsync(string variantId, CancellationToken cancellationToken)
    {
        var template = await compositions.GetTemplateByVariantAsync(variantId, cancellationToken);
        if (template is { IsActive: true })
        {
            var version = template.PublishedVersionId is { } id ? await compositions.GetVersionAsync(id, cancellationToken) : null;
            if (version is not { State: CompositionVersionStates.Published })
            {
                return Result.Failure<(IReadOnlyList<MaterialRequirement>, Guid?)>(CompositionErrors.NotPublishedYet);
            }

            // A perda esperada entra aqui: cotar sem ela é prometer o que a bancada não entrega.
            IReadOnlyList<MaterialRequirement> lines =
            [
                .. version.Lines.Select(l => new MaterialRequirement(l.InventoryItemId, l.Quantity * (1 + (l.ExpectedWastePercent / 100)), l.Required, l.FlexibleGroup)),
            ];
            return (lines, version.Id);
        }

        var link = await inventory.GetLinkAsync(variantId, cancellationToken);
        if (link is not { IsActive: true })
        {
            return Result.Failure<(IReadOnlyList<MaterialRequirement>, Guid?)>(AvailabilityErrors.NoSource);
        }

        return ((IReadOnlyList<MaterialRequirement>)[new MaterialRequirement(link.InventoryItemId, 1, true, null)], (Guid?)null);
    }
}
