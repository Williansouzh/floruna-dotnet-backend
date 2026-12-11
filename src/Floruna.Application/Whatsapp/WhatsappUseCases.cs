using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Domain.Whatsapp;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Whatsapp;

/// <summary>O token nunca sai daqui: a tela só sabe se existe.</summary>
public sealed record WhatsappConfigView(
    string WabaId, string PhoneNumberId, string DisplayNumber, IReadOnlyList<WhatsappTemplateRef> Templates, bool Active, bool HasAccessToken)
{
    public static WhatsappConfigView From(WhatsappConfig? c) => c is null
        ? new(string.Empty, string.Empty, string.Empty, [], false, false)
        : new(c.WabaId, c.PhoneNumberId ?? string.Empty, c.DisplayNumber, [.. c.Templates], c.Active, c.HasAccessToken);
}

public sealed record WhatsappConfigEnvelope(WhatsappConfigView WhatsappConfig);

public sealed record ConversationResponse(
    string Id, string Channel, string ExternalId, string PhoneNumberId, string? ExternalConversationId, string State, string Consent, string? ConsentAt,
    string ConsentSource, string StartedAt, string? LastInboundAt, string? HandedOffAt, string HandoffReason, string? CustomerId, string? LastOrderId,
    string CreatedAt, string UpdatedAt)
{
    public static ConversationResponse From(ConversationRef c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id.ToString(), c.Channel, c.ExternalId, c.PhoneNumberId, c.ExternalConversationId, c.State, c.Consent, Iso(c.ConsentAt), c.ConsentSource,
            CatalogMapping.Iso(c.StartedAt), Iso(c.LastInboundAt), Iso(c.HandedOffAt), c.HandoffReason, c.CustomerId?.ToString(), c.LastOrderId?.ToString(),
            CatalogMapping.Iso(c.CreatedAt), CatalogMapping.Iso(c.UpdatedAt));
    }

    private static string? Iso(DateTimeOffset? value) => value is { } v ? CatalogMapping.Iso(v) : null;
}

public sealed record ConversationList(IReadOnlyList<ConversationResponse> Conversations);

public interface IWhatsappRepository
{
    void Add(WhatsappConfig config);

    /// <summary>Configuração da loja, rastreada (null se a loja nunca configurou).</summary>
    Task<WhatsappConfig?> GetAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<ConversationRef>> ListConversationsAsync(string? state, int limit, CancellationToken cancellationToken);
}

public static class WhatsappSecretContexts
{
    /// <summary>Amarra o token à loja: o token da loja A, copiado para a loja B, não decifra.</summary>
    public static string CloudApiToken(TenantId tenantId) => $"whatsapp-cloud-api:{tenantId}";
}

public sealed record GetWhatsappConfigQuery : IQuery<WhatsappConfigEnvelope>;

public sealed record UpdateWhatsappConfigCommand(
    string? WabaId, string? PhoneNumberId, string? DisplayNumber, string? AccessToken, IReadOnlyList<WhatsappTemplateInput>? Templates, bool? Active)
    : ICommand<WhatsappConfigEnvelope>;

public sealed record WhatsappTemplateInput(string? Key, string? Name);

public sealed record ListConversationsQuery(string? State, int? Limit) : IQuery<ConversationList>;

internal sealed class UpdateWhatsappConfigValidator : AbstractValidator<UpdateWhatsappConfigCommand>
{
    public UpdateWhatsappConfigValidator()
    {
        RuleFor(x => x.WabaId).MaximumLength(WhatsappConfig.MaxWabaId);
        RuleFor(x => x.PhoneNumberId).MaximumLength(WhatsappConfig.MaxPhoneNumberId);
        RuleFor(x => x.DisplayNumber).MaximumLength(WhatsappConfig.MaxDisplayNumber);
        RuleFor(x => x.AccessToken).MaximumLength(500);
        RuleForEach(x => x.Templates).ChildRules(t =>
        {
            t.RuleFor(x => x.Key).Must(k => k is not null && WhatsappTemplateKeys.All.Contains(k)).WithMessage("key deve ser um de: " + string.Join(", ", WhatsappTemplateKeys.All));
            t.RuleFor(x => x.Name).NotNull().Length(1, WhatsappConfig.MaxTemplateName);
        });
    }
}

internal sealed class ListConversationsValidator : AbstractValidator<ListConversationsQuery>
{
    public ListConversationsValidator()
    {
        RuleFor(x => x.State).Must(s => s is null || ConversationStates.All.Contains(s)).WithMessage("state deve ser um de: " + string.Join(", ", ConversationStates.All));
        RuleFor(x => x.Limit).InclusiveBetween(1, 200).When(x => x.Limit is not null);
    }
}

internal sealed class WhatsappHandlers(IWhatsappRepository repository, ISecretProtector secrets, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetWhatsappConfigQuery, WhatsappConfigEnvelope>,
      ICommandHandler<UpdateWhatsappConfigCommand, WhatsappConfigEnvelope>,
      IQueryHandler<ListConversationsQuery, ConversationList>
{
    public async Task<Result<WhatsappConfigEnvelope>> Handle(GetWhatsappConfigQuery request, CancellationToken cancellationToken) =>
        new WhatsappConfigEnvelope(WhatsappConfigView.From(await repository.GetAsync(cancellationToken)));

    public async Task<Result<WhatsappConfigEnvelope>> Handle(UpdateWhatsappConfigCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        var existing = await repository.GetAsync(cancellationToken);
        var config = existing ?? WhatsappConfig.CreateEmpty(tenantId, now);

        // Token vazio limpa; preenchido é cifrado amarrado à loja. Ausente não mexe.
        var encrypted = request.AccessToken is null ? null : request.AccessToken.Length == 0 ? string.Empty : secrets.Protect(request.AccessToken, WhatsappSecretContexts.CloudApiToken(tenantId));
        var templates = request.Templates?.Select(t => new WhatsappTemplateRef(t.Key!, t.Name!)).ToList();
        var applied = config.Apply(new WhatsappConfigPatch(request.WabaId, request.PhoneNumberId, request.DisplayNumber, templates, encrypted, request.Active), now);
        if (applied.IsFailure)
        {
            return applied.Error;
        }

        if (existing is null)
        {
            repository.Add(config);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException ex) when (ex.ConstraintName.Contains("phone_number_id", StringComparison.Ordinal))
        {
            // Um número atende UMA loja: o índice único global decide a corrida.
            return WhatsappErrors.NumberTaken;
        }

        return new WhatsappConfigEnvelope(WhatsappConfigView.From(config));
    }

    public async Task<Result<ConversationList>> Handle(ListConversationsQuery request, CancellationToken cancellationToken) =>
        new ConversationList([.. (await repository.ListConversationsAsync(request.State, request.Limit ?? 50, cancellationToken)).Select(ConversationResponse.From)]);
}
