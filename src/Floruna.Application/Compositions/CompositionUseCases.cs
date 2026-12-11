using System.Text.Json.Serialization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Catalog;
using Floruna.Domain.Compositions;
using Floruna.Domain.Inventory;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Compositions;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record RecipeLineResponse(string InventoryItemId, decimal Quantity, string Unit, decimal ExpectedWastePercent, bool Required, string? FlexibleGroup);

public sealed record CompositionResponse(
    string Id, string ProductId, string VariantId, string Status, int Revision, string? DraftVersionId, string? PublishedVersionId, string CreatedAt, string UpdatedAt)
{
    public static CompositionResponse From(CompositionTemplate t)
    {
        ArgumentNullException.ThrowIfNull(t);
        return new(t.Id.ToString(), t.ProductId.ToString(), t.VariantId, t.Status, t.Revision, t.DraftVersionId?.ToString(), t.PublishedVersionId?.ToString(),
            CatalogMapping.Iso(t.CreatedAt), CatalogMapping.Iso(t.UpdatedAt));
    }
}

public sealed record CompositionVersionResponse(
    string Id, string TemplateId, int Version, string State, IReadOnlyList<RecipeLineResponse> Lines, string? PublishedAt, string CreatedAt, string UpdatedAt)
{
    public static CompositionVersionResponse From(CompositionVersion v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return new(v.Id.ToString(), v.TemplateId.ToString(), v.Version,
            v.State, [.. v.Lines.Select(l => new RecipeLineResponse(l.InventoryItemId.ToString(), l.Quantity, l.Unit, l.ExpectedWastePercent, l.Required, l.FlexibleGroup))],
            v.PublishedAt is { } at ? CatalogMapping.Iso(at) : null, CatalogMapping.Iso(v.CreatedAt), CatalogMapping.Iso(v.UpdatedAt));
    }
}

public sealed record CompositionPage(IReadOnlyList<CompositionResponse> Compositions, int Total, int Page, int Limit, int Pages);

/// <summary>Resposta de leitura, criação e publicação: o template e as versões que existirem.</summary>
public sealed record CompositionView(CompositionResponse Composition, CompositionVersionResponse? DraftVersion, CompositionVersionResponse? PublishedVersion);

public sealed record CompositionDraftResult(CompositionResponse Composition, CompositionVersionResponse DraftVersion);

public sealed record PublishedCompositionResult(CompositionResponse Composition, CompositionVersionResponse PublishedVersion);

public sealed record PublishResult(CompositionResponse Composition, CompositionVersionResponse PublishedVersion, CompositionVersionResponse DraftVersion);

public sealed record RecipeLineInput(string? InventoryItemId, decimal? Quantity, string? Unit, decimal? ExpectedWastePercent, bool? Required, string? FlexibleGroup);

/// <summary>Leituras (lado Q do CQRS).</summary>
public interface ICompositionQueries
{
    Task<(IReadOnlyList<CompositionResponse> Items, int Total)> ListAsync(int page, int limit, CancellationToken cancellationToken);
}

/// <summary>Regras das linhas que não dependem do banco (as que dependem ficam em <see cref="RecipeValidation"/>).</summary>
internal sealed class RecipeLineInputValidator : AbstractValidator<RecipeLineInput>
{
    public RecipeLineInputValidator()
    {
        RuleFor(x => x.InventoryItemId).NotEmpty().Must(v => Guid.TryParse(v, out _)).WithMessage("inventoryItemId deve ser um ID válido.");
        RuleFor(x => x.Quantity).NotNull().GreaterThan(0).Must(HasAtMost3Decimals).WithMessage("quantity deve ter no máximo 3 casas decimais.");
        RuleFor(x => x.Unit).NotEmpty().Must(u => u is not null && InventoryItemTypes.Units.Contains(u))
            .WithMessage("unit deve ser um de: " + string.Join(", ", InventoryItemTypes.Units));
        RuleFor(x => x.ExpectedWastePercent).InclusiveBetween(0, 100).When(x => x.ExpectedWastePercent is not null)
            .Must(v => v is null || decimal.Round(v.Value, 2) == v).WithMessage("expectedWastePercent deve ter no máximo 2 casas decimais.");
        RuleFor(x => x.FlexibleGroup).MaximumLength(40);
    }

    private static bool HasAtMost3Decimals(decimal? value) => value is null || decimal.Round(value.Value, 3) == value;
}

/// <summary>Valida as linhas contra o inventário da loja e as normaliza (defaults da Nest: perda 0, obrigatória, grupo vazio = null).</summary>
internal static class RecipeValidation
{
    public static async Task<Result<List<RecipeLine>>> ValidateAsync(IReadOnlyList<RecipeLineInput> input, ICompositionRepository repository, CancellationToken cancellationToken)
    {
        var lines = input.Select(l => new RecipeLine(
            Guid.Parse(l.InventoryItemId!), l.Quantity!.Value, l.Unit!, l.ExpectedWastePercent ?? 0, l.Required ?? true,
            string.IsNullOrWhiteSpace(l.FlexibleGroup) ? null : l.FlexibleGroup.Trim())).ToList();

        var items = (await repository.GetItemsAsync([.. lines.Select(l => l.InventoryItemId).Distinct()], cancellationToken)).ToDictionary(i => i.Id);
        foreach (var line in lines)
        {
            if (!items.TryGetValue(line.InventoryItemId, out var item))
            {
                return CompositionErrors.UnknownItem;
            }

            if (!item.IsActive)
            {
                return CompositionErrors.InactiveItem(item.Name);
            }

            // Sem submontagens: essa fronteira torna ciclos impossíveis.
            if (item.Type != InventoryItemTypes.Material)
            {
                return CompositionErrors.NestedComposition;
            }

            if (item.Unit != line.Unit)
            {
                return CompositionErrors.UnitMismatch(item.Name, item.Unit);
            }
        }

        return lines;
    }
}

// ── Comandos ──

public sealed record CreateCompositionCommand(string? VariantId, IReadOnlyList<RecipeLineInput>? Lines) : ICommand<CompositionDraftResult>;

public sealed record UpdateCompositionCommand(Guid Id, int? ExpectedRevision, IReadOnlyList<RecipeLineInput>? Lines, bool? Archive) : ICommand<UpdateCompositionResult>;

/// <summary>Edição de linhas devolve rascunho; arquivar devolve só o template.</summary>
public sealed record UpdateCompositionResult(
    CompositionResponse Composition, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompositionVersionResponse? DraftVersion);

public sealed record PublishCompositionCommand(Guid Id, int? ExpectedRevision) : ICommand<PublishResult>;

internal sealed class CreateCompositionValidator : AbstractValidator<CreateCompositionCommand>
{
    public CreateCompositionValidator()
    {
        RuleFor(x => x.VariantId).NotEmpty().Must(v => VariantId.IsValid(v)).WithMessage("ID de variação inválido.");
        RuleFor(x => x.Lines).NotNull().Must(l => l is { Count: >= 1 and <= 100 }).WithMessage("lines deve ter entre 1 e 100 itens.");
        RuleForEach(x => x.Lines).SetValidator(new RecipeLineInputValidator());
    }
}

internal sealed class UpdateCompositionValidator : AbstractValidator<UpdateCompositionCommand>
{
    public UpdateCompositionValidator()
    {
        RuleFor(x => x.ExpectedRevision).NotNull().GreaterThanOrEqualTo(1);
        RuleFor(x => x.Lines).Must(l => l is { Count: >= 1 and <= 100 }).When(x => x.Lines is not null).WithMessage("lines deve ter entre 1 e 100 itens.");
        RuleForEach(x => x.Lines).SetValidator(new RecipeLineInputValidator());
    }
}

internal sealed class PublishCompositionValidator : AbstractValidator<PublishCompositionCommand>
{
    public PublishCompositionValidator() => RuleFor(x => x.ExpectedRevision).NotNull().GreaterThanOrEqualTo(1);
}

internal sealed class CompositionCommandHandlers(ICompositionRepository compositions, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : ICommandHandler<CreateCompositionCommand, CompositionDraftResult>,
      ICommandHandler<UpdateCompositionCommand, UpdateCompositionResult>,
      ICommandHandler<PublishCompositionCommand, PublishResult>
{
    public async Task<Result<CompositionDraftResult>> Handle(CreateCompositionCommand request, CancellationToken cancellationToken)
    {
        var variant = await compositions.FindVariantAsync(request.VariantId!, cancellationToken);
        if (variant is null)
        {
            return CatalogErrors.VariantNotFound;
        }

        if (!variant.IsActive)
        {
            return CompositionErrors.InactiveVariant;
        }

        if (await compositions.GetTemplateByVariantAsync(variant.VariantId, cancellationToken) is not null)
        {
            return CompositionErrors.AlreadyExists;
        }

        var lines = await RecipeValidation.ValidateAsync(request.Lines!, compositions, cancellationToken);
        if (lines.IsFailure)
        {
            return lines.Error;
        }

        var (template, draft) = CompositionTemplate.Create(tenantContext.RequiredTenantId, variant.ProductId, variant.VariantId, lines.Value, clock.GetUtcNow());
        compositions.Add(template);
        compositions.Add(draft);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return CompositionErrors.AlreadyExists; // corrida: o índice único (loja, variação) decidiu
        }

        return new CompositionDraftResult(CompositionResponse.From(template), CompositionVersionResponse.From(draft));
    }

    public async Task<Result<UpdateCompositionResult>> Handle(UpdateCompositionCommand request, CancellationToken cancellationToken)
    {
        if (request.Archive == true && request.Lines is not null)
        {
            return CompositionErrors.ArchiveAndLines;
        }

        if (request.Archive != true && request.Lines is null)
        {
            return CompositionErrors.LinesRequired;
        }

        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var template = await compositions.GetTemplateForUpdateAsync(request.Id, ct);
            if (template is null)
            {
                return Result.Failure<UpdateCompositionResult>(CompositionErrors.NotFound);
            }

            if (!template.IsActive)
            {
                return Result.Failure<UpdateCompositionResult>(CompositionErrors.Archived);
            }

            var now = clock.GetUtcNow();
            if (request.Archive == true)
            {
                var claimed = template.ClaimRevision(request.ExpectedRevision!.Value, now);
                if (claimed.IsFailure)
                {
                    return Result.Failure<UpdateCompositionResult>(claimed.Error);
                }

                template.Archive(now);
                if (!await compositions.SetVariantProductionPolicyAsync(template.VariantId, ProductionPolicies.FinishedGood, now, ct))
                {
                    return Result.Failure<UpdateCompositionResult>(CatalogErrors.VariantNotFound);
                }

                await unitOfWork.SaveChangesAsync(ct);
                return Result.Success(new UpdateCompositionResult(CompositionResponse.From(template), null));
            }

            var lines = await RecipeValidation.ValidateAsync(request.Lines!, compositions, ct);
            if (lines.IsFailure)
            {
                return Result.Failure<UpdateCompositionResult>(lines.Error);
            }

            var revision = template.ClaimRevision(request.ExpectedRevision!.Value, now);
            if (revision.IsFailure)
            {
                return Result.Failure<UpdateCompositionResult>(revision.Error);
            }

            var draft = template.DraftVersionId is { } draftId ? await compositions.GetVersionAsync(draftId, ct) : null;
            if (draft is null)
            {
                return Result.Failure<UpdateCompositionResult>(CompositionErrors.PublishedIsImmutable);
            }

            var replaced = draft.ReplaceLines(lines.Value, now);
            if (replaced.IsFailure)
            {
                return Result.Failure<UpdateCompositionResult>(replaced.Error);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new UpdateCompositionResult(CompositionResponse.From(template), CompositionVersionResponse.From(draft)));
        }, cancellationToken);
    }

    public async Task<Result<PublishResult>> Handle(PublishCompositionCommand request, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var template = await compositions.GetTemplateForUpdateAsync(request.Id, ct);
            if (template is null)
            {
                return Result.Failure<PublishResult>(CompositionErrors.NotFound);
            }

            if (!template.IsActive)
            {
                return Result.Failure<PublishResult>(CompositionErrors.Archived);
            }

            var draft = template.DraftVersionId is { } draftId ? await compositions.GetVersionAsync(draftId, ct) : null;
            if (draft is not { State: CompositionVersionStates.Draft })
            {
                return Result.Failure<PublishResult>(CompositionErrors.NoEditableDraft);
            }

            if (draft.Lines.Count == 0)
            {
                return Result.Failure<PublishResult>(CompositionErrors.EmptyRecipe);
            }

            var variant = await compositions.FindVariantAsync(template.VariantId, ct);
            if (variant is null)
            {
                return Result.Failure<PublishResult>(CatalogErrors.VariantNotFound);
            }

            if (!variant.IsActive)
            {
                return Result.Failure<PublishResult>(CompositionErrors.InactiveVariantOnPublish);
            }

            // O material pode ter sido alterado ou desativado desde a última edição.
            var recheck = await RecipeValidation.ValidateAsync(
                [.. draft.Lines.Select(l => new RecipeLineInput(l.InventoryItemId.ToString(), l.Quantity, l.Unit, l.ExpectedWastePercent, l.Required, l.FlexibleGroup))],
                compositions, ct);
            if (recheck.IsFailure)
            {
                return Result.Failure<PublishResult>(recheck.Error);
            }

            var now = clock.GetUtcNow();
            var claimed = template.ClaimRevision(request.ExpectedRevision!.Value, now);
            if (claimed.IsFailure)
            {
                return Result.Failure<PublishResult>(claimed.Error);
            }

            var published = draft.Publish(now);
            if (published.IsFailure)
            {
                return Result.Failure<PublishResult>(published.Error);
            }

            var nextDraft = template.AdvanceAfterPublish(draft, now);
            compositions.Add(nextDraft);
            if (!await compositions.SetVariantProductionPolicyAsync(template.VariantId, ProductionPolicies.Composition, now, ct))
            {
                return Result.Failure<PublishResult>(CatalogErrors.VariantNotFound);
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Success(new PublishResult(CompositionResponse.From(template), CompositionVersionResponse.From(draft), CompositionVersionResponse.From(nextDraft)));
        }, cancellationToken);
}

// ── Consultas ──

public sealed record ListCompositionsQuery(int Page, int Limit) : IQuery<CompositionPage>;

public sealed record GetCompositionQuery(Guid Id) : IQuery<CompositionView>;

public sealed record GetPublishedCompositionQuery(string VariantId) : IQuery<PublishedCompositionResult>;

internal sealed class CompositionQueryHandlers(ICompositionQueries queries, ICompositionRepository compositions)
    : IQueryHandler<ListCompositionsQuery, CompositionPage>,
      IQueryHandler<GetCompositionQuery, CompositionView>,
      IQueryHandler<GetPublishedCompositionQuery, PublishedCompositionResult>
{
    public async Task<Result<CompositionPage>> Handle(ListCompositionsQuery request, CancellationToken cancellationToken)
    {
        var (items, total) = await queries.ListAsync(request.Page, request.Limit, cancellationToken);
        return new CompositionPage(items, total, request.Page, request.Limit, (int)Math.Ceiling(total / (double)request.Limit));
    }

    public async Task<Result<CompositionView>> Handle(GetCompositionQuery request, CancellationToken cancellationToken)
    {
        var template = await compositions.GetTemplateAsync(request.Id, cancellationToken);
        if (template is null)
        {
            return CompositionErrors.NotFound;
        }

        var draft = template.DraftVersionId is { } d ? await compositions.GetVersionAsync(d, cancellationToken) : null;
        var published = template.PublishedVersionId is { } p ? await compositions.GetVersionAsync(p, cancellationToken) : null;
        return new CompositionView(CompositionResponse.From(template), draft is null ? null : CompositionVersionResponse.From(draft), published is null ? null : CompositionVersionResponse.From(published));
    }

    public async Task<Result<PublishedCompositionResult>> Handle(GetPublishedCompositionQuery request, CancellationToken cancellationToken)
    {
        var template = await compositions.GetTemplateByVariantAsync(request.VariantId, cancellationToken);
        if (template is not { IsActive: true })
        {
            return CompositionErrors.ActiveNotFound;
        }

        var version = template.PublishedVersionId is { } p ? await compositions.GetVersionAsync(p, cancellationToken) : null;
        if (version is not { State: CompositionVersionStates.Published })
        {
            return CompositionErrors.NotPublishedYet;
        }

        return new PublishedCompositionResult(CompositionResponse.From(template), CompositionVersionResponse.From(version));
    }
}
