using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Communications;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Communications;

// Formato idêntico ao toJSON do Nest (id, sem tenantId, datas ISO).

public sealed record NotificationTemplateResponse(
    string Id, string Key, int Version, string Subject, string Body, string Source, bool Active, string? PublishedBy, string PublishedAt, string CreatedAt, string UpdatedAt)
{
    public static NotificationTemplateResponse From(NotificationTemplate t)
    {
        ArgumentNullException.ThrowIfNull(t);
        return new(t.Id.ToString(), t.Key, t.Version, t.Subject, t.Body, t.Source, t.Active, t.PublishedBy?.ToString(), CatalogMapping.Iso(t.PublishedAt),
            CatalogMapping.Iso(t.CreatedAt), CatalogMapping.Iso(t.UpdatedAt));
    }
}

public sealed record NotificationTemplateList(IReadOnlyList<NotificationTemplateResponse> NotificationTemplates);

public sealed record NotificationTemplateVersionList(IReadOnlyList<NotificationTemplateResponse> NotificationTemplateVersions);

public sealed record NotificationTemplateEnvelope(NotificationTemplateResponse NotificationTemplate);

public interface INotificationTemplateRepository
{
    /// <summary>Versão em uso da chave; a v1 padrão nasce na primeira consulta (idempotente sob corrida).</summary>
    Task<NotificationTemplate> EnsureActiveAsync(string key, CancellationToken cancellationToken);

    /// <summary>Trava a versão vigente (exige transação) e a devolve rastreada.</summary>
    Task<NotificationTemplate> LockActiveAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationTemplate>> VersionsAsync(string key, int limit, CancellationToken cancellationToken);

    void Add(NotificationTemplate template);
}

public sealed record ListNotificationTemplatesQuery : IQuery<NotificationTemplateList>;

public sealed record ListNotificationTemplateVersionsQuery(string Key) : IQuery<NotificationTemplateVersionList>;

public sealed record PublishNotificationTemplateCommand(string Key, string? Subject, string? Body, Guid? PublishedBy) : ICommand<NotificationTemplateEnvelope>;

internal sealed class PublishNotificationTemplateValidator : AbstractValidator<PublishNotificationTemplateCommand>
{
    public PublishNotificationTemplateValidator()
    {
        RuleFor(x => x.Key).Must(k => NotificationTemplateKeys.All.Contains(k)).WithMessage("key deve ser um de: " + string.Join(", ", NotificationTemplateKeys.All));
        RuleFor(x => x.Subject).NotNull().Length(3, NotificationTemplate.MaxSubject);
        RuleFor(x => x.Body).NotNull().Length(3, NotificationTemplate.MaxBody);
    }
}

internal sealed class ListNotificationTemplateVersionsValidator : AbstractValidator<ListNotificationTemplateVersionsQuery>
{
    public ListNotificationTemplateVersionsValidator() =>
        RuleFor(x => x.Key).Must(k => NotificationTemplateKeys.All.Contains(k)).WithMessage("key deve ser um de: " + string.Join(", ", NotificationTemplateKeys.All));
}

internal sealed class NotificationTemplateHandlers(INotificationTemplateRepository repository, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<ListNotificationTemplatesQuery, NotificationTemplateList>,
      IQueryHandler<ListNotificationTemplateVersionsQuery, NotificationTemplateVersionList>,
      ICommandHandler<PublishNotificationTemplateCommand, NotificationTemplateEnvelope>
{
    public async Task<Result<NotificationTemplateList>> Handle(ListNotificationTemplatesQuery request, CancellationToken cancellationToken)
    {
        var active = new List<NotificationTemplateResponse>();
        foreach (var key in NotificationTemplateKeys.All)
        {
            active.Add(NotificationTemplateResponse.From(await repository.EnsureActiveAsync(key, cancellationToken)));
        }

        return new NotificationTemplateList(active);
    }

    public async Task<Result<NotificationTemplateVersionList>> Handle(ListNotificationTemplateVersionsQuery request, CancellationToken cancellationToken) =>
        new NotificationTemplateVersionList([.. (await repository.VersionsAsync(request.Key, 50, cancellationToken)).Select(NotificationTemplateResponse.From)]);

    public async Task<Result<NotificationTemplateEnvelope>> Handle(PublishNotificationTemplateCommand request, CancellationToken cancellationToken)
    {
        var check = NotificationTemplate.Validate(request.Key, request.Subject!, request.Body!);
        if (check.IsFailure)
        {
            return check.Error;
        }

        // Garante a v1 antes de abrir a transação; a trava e a troca de versão acontecem juntas.
        await repository.EnsureActiveAsync(request.Key, cancellationToken);
        return await unitOfWork.ExecuteInTransactionAsync<Result<NotificationTemplateEnvelope>>(async ct =>
        {
            var current = await repository.LockActiveAsync(request.Key, ct);
            var next = current.PublishNext(request.Subject!, request.Body!, request.PublishedBy, clock.GetUtcNow());
            if (next.IsFailure)
            {
                return next.Error;
            }

            // A desativação sai antes: o índice parcial só admite uma versão ativa por chave.
            current.Deactivate(clock.GetUtcNow());
            await unitOfWork.SaveChangesAsync(ct);
            repository.Add(next.Value);
            await unitOfWork.SaveChangesAsync(ct);
            return new NotificationTemplateEnvelope(NotificationTemplateResponse.From(next.Value));
        }, cancellationToken);
    }
}
