using Floruna.SharedKernel;

namespace Floruna.Domain.Compositions;

/// <summary>Linha da receita: quanto de cada material entra numa unidade do produto, com a perda esperada.</summary>
public sealed record RecipeLine(Guid InventoryItemId, decimal Quantity, string Unit, decimal ExpectedWastePercent, bool Required, string? FlexibleGroup);

public static class CompositionStatuses
{
    public const string Active = "active";
    public const string Archived = "archived";
}

public static class CompositionVersionStates
{
    public const string Draft = "draft";
    public const string Published = "published";
}

public static class CompositionErrors
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Composição não encontrada.");
    public static readonly Error ActiveNotFound = Error.NotFound("NOT_FOUND", "Composição ativa não encontrada.");
    public static readonly Error NotPublishedYet = Error.NotFound("NOT_FOUND", "A composição ainda não foi publicada.");
    public static readonly Error Archived = Error.Validation("VALIDATION_ERROR", "A composição está arquivada.");
    public static readonly Error AlreadyExists = Error.Conflict("CONFLICT", "A variação já possui uma composição.");
    public static readonly Error InactiveVariant = Error.Validation("VALIDATION_ERROR", "Não é possível criar composição para uma variação desativada.");
    public static readonly Error InactiveVariantOnPublish = Error.Validation("VALIDATION_ERROR", "Não é possível publicar composição de uma variação desativada.");
    public static readonly Error EmptyRecipe = Error.Validation("VALIDATION_ERROR", "Uma composição vazia não pode ser publicada.");
    public static readonly Error ArchiveAndLines = Error.Validation("VALIDATION_ERROR", "Arquivamento e edição de linhas devem ser operações separadas.");
    public static readonly Error LinesRequired = Error.Validation("VALIDATION_ERROR", "Informe as linhas que serão atualizadas.");
    public static readonly Error RevisionConflict = Error.Conflict("CONFLICT", "A composição foi alterada por outra operação. Recarregue e tente novamente.");
    public static readonly Error PublishedIsImmutable = Error.Conflict("CONFLICT", "A versão publicada não pode ser editada.");
    public static readonly Error NoEditableDraft = Error.Conflict("CONFLICT", "A composição não possui draft editável.");
    public static readonly Error AlreadyPublished = Error.Conflict("CONFLICT", "A versão já foi publicada.");
    public static readonly Error UnknownItem = Error.Validation("VALIDATION_ERROR", "A receita referencia item inexistente ou de outra loja.");
    public static readonly Error NestedComposition = Error.Validation("VALIDATION_ERROR", "Receitas aceitam somente materiais; composições aninhadas não são suportadas.");

    public static Error InactiveItem(string name) => Error.Validation("VALIDATION_ERROR", $"O item de inventário \"{name}\" está desativado.");

    public static Error UnitMismatch(string name, string unit) =>
        Error.Validation("VALIDATION_ERROR", $"A unidade de \"{name}\" deve ser {unit}; conversão implícita não é permitida.");
}

/// <summary>
/// Snapshot de receita. Somente versões em <c>draft</c> podem ser alteradas; publicar congela a versão e o
/// template abre a próxima.
/// </summary>
public sealed class CompositionVersion : Entity<Guid>, ITenantOwned
{
    private CompositionVersion()
        : base(Guid.Empty)
    {
        State = CompositionVersionStates.Draft;
        Lines = [];
    }

    internal CompositionVersion(TenantId tenantId, Guid templateId, int version, IEnumerable<RecipeLine> lines, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        TemplateId = templateId;
        Version = version;
        State = CompositionVersionStates.Draft;
        Lines = Copy(lines);
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid TemplateId { get; private set; }

    public int Version { get; private set; }

    public string State { get; private set; }

    public List<RecipeLine> Lines { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Cópia profunda: cada versão é dona das suas linhas (o EF não aceita a mesma instância em dois donos).</summary>
    private static List<RecipeLine> Copy(IEnumerable<RecipeLine> lines) => [.. lines.Select(l => l with { })];

    public Result ReplaceLines(IEnumerable<RecipeLine> lines, DateTimeOffset now)
    {
        if (State != CompositionVersionStates.Draft)
        {
            return CompositionErrors.PublishedIsImmutable;
        }

        Lines = Copy(lines);
        UpdatedAt = now;
        return Result.Success();
    }

    public Result Publish(DateTimeOffset now)
    {
        if (State != CompositionVersionStates.Draft)
        {
            return CompositionErrors.AlreadyPublished;
        }

        State = CompositionVersionStates.Published;
        PublishedAt = now;
        UpdatedAt = now;
        return Result.Success();
    }
}

/// <summary>Identidade estável da receita de uma variação; o conteúdo vive em <see cref="CompositionVersion"/>.</summary>
public sealed class CompositionTemplate : AggregateRoot<Guid>, ITenantOwned
{
    private CompositionTemplate()
        : base(Guid.Empty)
    {
        VariantId = string.Empty;
        Status = CompositionStatuses.Active;
    }

    private CompositionTemplate(TenantId tenantId, Guid productId, string variantId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        ProductId = productId;
        VariantId = variantId;
        Status = CompositionStatuses.Active;
        Revision = 1;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid ProductId { get; private set; }

    public string VariantId { get; private set; }

    public string Status { get; private set; }

    /// <summary>Revisão do agregado, usada como compare-and-swap em edição, publicação e arquivamento.</summary>
    public int Revision { get; private set; }

    public Guid? DraftVersionId { get; private set; }

    public Guid? PublishedVersionId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsActive => Status == CompositionStatuses.Active;

    /// <summary>Cria o template já com a primeira versão em rascunho.</summary>
    public static (CompositionTemplate Template, CompositionVersion Draft) Create(
        TenantId tenantId, Guid productId, string variantId, IEnumerable<RecipeLine> lines, DateTimeOffset now)
    {
        var template = new CompositionTemplate(tenantId, productId, variantId, now);
        var draft = new CompositionVersion(tenantId, template.Id, 1, lines, now);
        template.DraftVersionId = draft.Id;
        template.Raise(new CompositionCreated(template.Id, tenantId, variantId, draft.Id, now));
        return (template, draft);
    }

    /// <summary>Reserva a revisão: só quem leu a revisão atual escreve (outro escritor recebe conflito).</summary>
    public Result ClaimRevision(int expected, DateTimeOffset now)
    {
        if (!IsActive || Revision != expected)
        {
            return CompositionErrors.RevisionConflict;
        }

        Revision++;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>A versão em rascunho foi publicada: ela vira a vigente e o template abre a próxima (cópia das linhas), devolvida aqui.</summary>
    public CompositionVersion AdvanceAfterPublish(CompositionVersion published, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(published);
        var next = new CompositionVersion(TenantId, Id, published.Version + 1, published.Lines, now);
        PublishedVersionId = published.Id;
        DraftVersionId = next.Id;
        UpdatedAt = now;
        Raise(new CompositionVersionPublished(Id, TenantId, VariantId, published.Id, published.Version, next.Id, now));
        return next;
    }

    public void Archive(DateTimeOffset now)
    {
        Status = CompositionStatuses.Archived;
        UpdatedAt = now;
        Raise(new CompositionArchived(Id, TenantId, VariantId, now));
    }
}

public sealed record CompositionCreated(Guid CompositionId, TenantId TenantId, string VariantId, Guid DraftVersionId, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

public sealed record CompositionVersionPublished(
    Guid CompositionId, TenantId TenantId, string VariantId, Guid PublishedVersionId, int PublishedVersion, Guid NextDraftVersionId, DateTimeOffset OccurredAt)
    : DomainEvent(OccurredAt);

public sealed record CompositionArchived(Guid CompositionId, TenantId TenantId, string VariantId, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

/// <summary>Visão de uma variação do catálogo, só o que a composição precisa dela.</summary>
public sealed record VariantRef(Guid ProductId, string VariantId, bool IsActive);

public interface ICompositionRepository
{
    void Add(CompositionTemplate template);

    void Add(CompositionVersion version);

    Task<CompositionTemplate?> GetTemplateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Trava a linha do template (exige transação): duas publicações/edições concorrentes não se cruzam.</summary>
    Task<CompositionTemplate?> GetTemplateForUpdateAsync(Guid id, CancellationToken cancellationToken);

    Task<CompositionTemplate?> GetTemplateByVariantAsync(string variantId, CancellationToken cancellationToken);

    Task<CompositionVersion?> GetVersionAsync(Guid id, CancellationToken cancellationToken);

    Task<VariantRef?> FindVariantAsync(string variantId, CancellationToken cancellationToken);

    /// <summary>Liga/desliga a variação à receita (política de produção). Falso se a variação não existe mais.</summary>
    Task<bool> SetVariantProductionPolicyAsync(string variantId, string policy, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<InventoryItemRef>> GetItemsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>Visão de um item de inventário, só o que a validação da receita precisa.</summary>
public sealed record InventoryItemRef(Guid Id, string Name, string Type, string Unit, bool IsActive);
