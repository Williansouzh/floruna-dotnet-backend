using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.I18n;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.I18n;

public sealed record MessagesResponse(IReadOnlyDictionary<string, string> Messages);

public sealed record StoredOverrideResponse(string Locale, string Key, string Value, string BaselineHash, string UpdatedAt)
{
    public static StoredOverrideResponse From(TranslationOverride o)
    {
        ArgumentNullException.ThrowIfNull(o);
        return new(o.Locale, o.Key, o.Value, o.BaselineHash, CatalogMapping.Iso(o.UpdatedAt));
    }
}

public sealed record ManagedOverridesResponse(IReadOnlyList<StoredOverrideResponse> Overrides);

/// <summary>Armazenamento das traduções da plataforma (sem escopo de loja).</summary>
public interface ITranslationStore
{
    /// <summary>Mensagens publicadas do idioma (chave → texto), do cache quando houver.</summary>
    Task<IReadOnlyDictionary<string, string>> MessagesAsync(string locale, CancellationToken cancellationToken);

    Task<IReadOnlyList<TranslationOverride>> ListAsync(string locale, CancellationToken cancellationToken);

    /// <summary>Grava ou substitui (uma tradução por chave por idioma), atomicamente.</summary>
    Task UpsertAsync(TranslationOverride value, CancellationToken cancellationToken);

    Task RemoveAsync(string locale, string key, CancellationToken cancellationToken);
}

/// <summary>Catálogo em arquivo da API (e-mail e notificação): o baseline que o painel mostra como original.</summary>
public interface IApiMessageCatalog
{
    IReadOnlyDictionary<string, string> Baseline(string locale);
}

public sealed record GetTranslationOverridesQuery(string? Locale) : IQuery<MessagesResponse>;

public sealed record GetApiBaselineQuery(string? Locale) : IQuery<MessagesResponse>;

public sealed record ListManagedOverridesQuery(string? Locale) : IQuery<ManagedOverridesResponse>;

public sealed record UpsertTranslationCommand(string? Locale, string? Key, string? Value, string? BaselineHash, Guid UserId) : ICommand;

public sealed record RemoveTranslationCommand(string Locale, string Key) : ICommand;

internal sealed class UpsertTranslationValidator : AbstractValidator<UpsertTranslationCommand>
{
    public UpsertTranslationValidator()
    {
        RuleFor(x => x.Locale).Must(SupportedLocales.IsSupported).WithMessage("locale deve ser um de: " + string.Join(", ", SupportedLocales.All));
        RuleFor(x => x.Key).NotNull().Length(1, TranslationOverride.MaxKey);
        RuleFor(x => x.Value).NotNull().MaximumLength(TranslationOverride.MaxValue);
        RuleFor(x => x.BaselineHash).NotNull().Length(1, TranslationOverride.MaxHash);
    }
}

internal sealed class TranslationHandlers(ITranslationStore store, IApiMessageCatalog catalog, TimeProvider clock)
    : IQueryHandler<GetTranslationOverridesQuery, MessagesResponse>,
      IQueryHandler<GetApiBaselineQuery, MessagesResponse>,
      IQueryHandler<ListManagedOverridesQuery, ManagedOverridesResponse>,
      ICommandHandler<UpsertTranslationCommand>,
      ICommandHandler<RemoveTranslationCommand>
{
    public async Task<Result<MessagesResponse>> Handle(GetTranslationOverridesQuery request, CancellationToken cancellationToken)
    {
        if (!SupportedLocales.IsSupported(request.Locale))
        {
            return I18nErrors.UnsupportedLocale(request.Locale);
        }

        // As chaves da API ficam de fora: no catálogo do front inventariam um namespace que nenhum t() referencia.
        var all = await store.MessagesAsync(request.Locale!, cancellationToken);
        return new MessagesResponse(all.Where(m => !m.Key.StartsWith(TranslationOverride.ApiPrefix, StringComparison.Ordinal)).ToDictionary(m => m.Key, m => m.Value));
    }

    public Task<Result<MessagesResponse>> Handle(GetApiBaselineQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(SupportedLocales.IsSupported(request.Locale)
            ? Result.Success(new MessagesResponse(catalog.Baseline(request.Locale!)))
            : Result.Failure<MessagesResponse>(I18nErrors.UnsupportedLocale(request.Locale)));

    public async Task<Result<ManagedOverridesResponse>> Handle(ListManagedOverridesQuery request, CancellationToken cancellationToken)
    {
        if (!SupportedLocales.IsSupported(request.Locale))
        {
            return I18nErrors.UnsupportedLocale(request.Locale);
        }

        return new ManagedOverridesResponse([.. (await store.ListAsync(request.Locale!, cancellationToken)).Select(StoredOverrideResponse.From)]);
    }

    public async Task<Result> Handle(UpsertTranslationCommand request, CancellationToken cancellationToken)
    {
        var created = TranslationOverride.Create(request.Locale!, request.Key!, request.Value!, request.BaselineHash!, request.UserId, clock.GetUtcNow());
        if (created.IsFailure)
        {
            return created.Error;
        }

        await store.UpsertAsync(created.Value, cancellationToken);
        return Result.Success();
    }

    public async Task<Result> Handle(RemoveTranslationCommand request, CancellationToken cancellationToken)
    {
        await store.RemoveAsync(request.Locale, request.Key, cancellationToken);
        return Result.Success();
    }
}
