using System.Globalization;
using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Catalog;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Storefront;

// Contrato do Nest: o recurso se chama "campaign".

public sealed record CampaignResponse(
    string Id, string Name, string Slug, bool Published, string StartsAt, string EndsAt, string HeroTitle, string HeroSubtitle,
    string HeroImage, string CtaLabel, string CtaHref, string AccentColor, string AnnouncementText, bool ShowCountdown,
    string CollectionTitle, IReadOnlyList<string> ProductIds, string CreatedAt, string UpdatedAt, string State, bool IsActiveNow,
    string Layout)
{
    public static CampaignResponse From(Campaign c, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id.ToString(), c.Name, c.Slug, c.Published, CatalogMapping.Iso(c.StartsAt), CatalogMapping.Iso(c.EndsAt), c.HeroTitle,
            c.HeroSubtitle, c.HeroImage, c.CtaLabel, c.CtaHref, c.AccentColor, c.AnnouncementText, c.ShowCountdown, c.CollectionTitle,
            [.. c.ProductIds.Select(id => id.ToString())], CatalogMapping.Iso(c.CreatedAt), CatalogMapping.Iso(c.UpdatedAt), c.State(now), c.IsActiveNow(now), c.Layout);
    }
}

public sealed record CampaignEnvelope(CampaignResponse Campaign);

public sealed record CampaignList(IReadOnlyList<CampaignResponse> Campaigns);

/// <summary>Campanha que veste a vitrine (ou <c>null</c>) com os produtos curados, sem custo e só ativos.</summary>
public sealed record ActiveCampaignResponse(CampaignResponse? Campaign, IReadOnlyList<ProductResponse> Products);

public sealed record CampaignInput(
    string? Name, string? Slug, bool? Published, string? StartsAt, string? EndsAt, string? HeroTitle, string? HeroSubtitle, string? HeroImage,
    string? CtaLabel, string? CtaHref, string? AccentColor, string? AnnouncementText, bool? ShowCountdown, string? CollectionTitle,
    IReadOnlyList<string>? ProductIds, string? Layout = null);

public sealed record GetActiveCampaignQuery : IQuery<ActiveCampaignResponse>;

public sealed record GetCampaignBySlugQuery(string Slug) : IQuery<ActiveCampaignResponse>;

public sealed record ListCampaignsQuery : IQuery<CampaignList>;

public sealed record GetCampaignQuery(Guid Id) : IQuery<CampaignEnvelope>;

public sealed record CreateCampaignCommand(CampaignInput Input) : ICommand<CampaignEnvelope>;

public sealed record UpdateCampaignCommand(Guid Id, CampaignInput Input) : ICommand<CampaignEnvelope>;

public sealed record DeleteCampaignCommand(Guid Id) : ICommand<bool>;

internal abstract partial class CampaignInputValidatorBase : AbstractValidator<CampaignInput>
{
    /// <param name="partial">PUT parcial: só valida o que veio.</param>
    protected CampaignInputValidatorBase(bool partial)
    {
        RuleFor(x => x.Name).NotEmpty().Length(2, 120).When(x => !partial || x.Name is not null);
        RuleFor(x => x.Slug).Matches(SlugPattern()).MaximumLength(60).When(x => !string.IsNullOrEmpty(x.Slug)).WithMessage("Slug inválido.");
        RuleFor(x => x.StartsAt).Must(IsIso).When(x => !partial || x.StartsAt is not null).WithMessage("startsAt deve ser uma data ISO 8601 válida.");
        RuleFor(x => x.EndsAt).Must(IsIso).When(x => !partial || x.EndsAt is not null).WithMessage("endsAt deve ser uma data ISO 8601 válida.");
        RuleFor(x => x.HeroTitle).MaximumLength(120);
        RuleFor(x => x.HeroSubtitle).MaximumLength(200);
        RuleFor(x => x.HeroImage).MaximumLength(500);
        RuleFor(x => x.CtaLabel).MaximumLength(60);
        RuleFor(x => x.CtaHref).MaximumLength(200);
        RuleFor(x => x.AccentColor).Matches(HexColor()).When(x => !string.IsNullOrEmpty(x.AccentColor)).WithMessage("accentColor deve ser uma cor hexadecimal.");
        RuleFor(x => x.AnnouncementText).MaximumLength(160);
        RuleFor(x => x.CollectionTitle).MaximumLength(120);
        RuleFor(x => x.Layout).Must(CampaignLayouts.IsValid).When(x => x.Layout is not null)
            .WithMessage($"layout deve ser um de: {string.Join(", ", CampaignLayouts.All)}.");
        RuleFor(x => x.ProductIds).Must(ids => ids!.Count <= 48).When(x => x.ProductIds is not null).WithMessage("productIds aceita no máximo 48 itens.");
        RuleForEach(x => x.ProductIds).Must(id => Guid.TryParse(id, out _)).WithMessage("productIds deve conter ids de produto válidos.");
    }

    internal static bool TryParseIso(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);

    private static bool IsIso(string? value) => TryParseIso(value, out _);

    [GeneratedRegex("^[a-z0-9-]*$")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^#?([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColor();
}

internal sealed class FullCampaignInputValidator() : CampaignInputValidatorBase(partial: false);

internal sealed class PartialCampaignInputValidator() : CampaignInputValidatorBase(partial: true);

internal sealed class CreateCampaignValidator : AbstractValidator<CreateCampaignCommand>
{
    public CreateCampaignValidator() => RuleFor(x => x.Input).SetValidator(new FullCampaignInputValidator());
}

internal sealed class UpdateCampaignValidator : AbstractValidator<UpdateCampaignCommand>
{
    public UpdateCampaignValidator() => RuleFor(x => x.Input).SetValidator(new PartialCampaignInputValidator());
}

internal sealed class CampaignHandlers(IStorefrontStore store, ICatalogQueries catalog, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetActiveCampaignQuery, ActiveCampaignResponse>,
      IQueryHandler<GetCampaignBySlugQuery, ActiveCampaignResponse>,
      IQueryHandler<ListCampaignsQuery, CampaignList>,
      IQueryHandler<GetCampaignQuery, CampaignEnvelope>,
      ICommandHandler<CreateCampaignCommand, CampaignEnvelope>,
      ICommandHandler<UpdateCampaignCommand, CampaignEnvelope>,
      ICommandHandler<DeleteCampaignCommand, bool>
{
    public async Task<Result<ActiveCampaignResponse>> Handle(GetActiveCampaignQuery request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var candidates = await store.ActiveCampaignCandidatesAsync(now, cancellationToken);
        return candidates.FirstOrDefault(c => c.IsActiveNow(now)) is { } active
            ? await WithProductsAsync(active, now, cancellationToken)
            : new ActiveCampaignResponse(null, []);
    }

    public async Task<Result<ActiveCampaignResponse>> Handle(GetCampaignBySlugQuery request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var campaign = await store.GetCampaignBySlugAsync(request.Slug, cancellationToken);
        return campaign is null || !campaign.IsActiveNow(now) ? Campaign.NotFound : await WithProductsAsync(campaign, now, cancellationToken);
    }

    public async Task<Result<CampaignList>> Handle(ListCampaignsQuery request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return new CampaignList([.. (await store.ListCampaignsAsync(cancellationToken)).Select(c => CampaignResponse.From(c, now))]);
    }

    public async Task<Result<CampaignEnvelope>> Handle(GetCampaignQuery request, CancellationToken cancellationToken) =>
        await store.GetCampaignAsync(request.Id, cancellationToken) is { } campaign
            ? new CampaignEnvelope(CampaignResponse.From(campaign, clock.GetUtcNow()))
            : Campaign.NotFound;

    public async Task<Result<CampaignEnvelope>> Handle(CreateCampaignCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var created = Campaign.Create(tenantContext.RequiredTenantId, Spec(request.Input, null), now);
        if (created.IsFailure)
        {
            return created.Error;
        }

        if (await store.CampaignSlugTakenAsync(created.Value.Slug, null, cancellationToken))
        {
            return Campaign.SlugTaken;
        }

        store.Add(created.Value);
        return await SaveAsync(created.Value, now, cancellationToken);
    }

    public async Task<Result<CampaignEnvelope>> Handle(UpdateCampaignCommand request, CancellationToken cancellationToken)
    {
        var campaign = await store.GetCampaignAsync(request.Id, cancellationToken);
        if (campaign is null)
        {
            return Campaign.NotFound;
        }

        var now = clock.GetUtcNow();
        var updated = campaign.Update(Spec(request.Input, campaign), now);
        if (updated.IsFailure)
        {
            return updated.Error;
        }

        if (await store.CampaignSlugTakenAsync(campaign.Slug, campaign.Id, cancellationToken))
        {
            return Campaign.SlugTaken;
        }

        return await SaveAsync(campaign, now, cancellationToken);
    }

    public async Task<Result<bool>> Handle(DeleteCampaignCommand request, CancellationToken cancellationToken)
    {
        var campaign = await store.GetCampaignAsync(request.Id, cancellationToken);
        if (campaign is null)
        {
            return Campaign.NotFound;
        }

        store.Remove(campaign);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<Result<CampaignEnvelope>> SaveAsync(Campaign campaign, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return new CampaignEnvelope(CampaignResponse.From(campaign, now));
        }
        catch (UniqueConstraintViolationException)
        {
            return Campaign.SlugTaken; // corrida: o índice único decidiu
        }
    }

    private async Task<Result<ActiveCampaignResponse>> WithProductsAsync(Campaign campaign, DateTimeOffset now, CancellationToken cancellationToken) =>
        new ActiveCampaignResponse(CampaignResponse.From(campaign, now), await StorefrontProducts.ActiveInOrderAsync(catalog, campaign.ProductIds, cancellationToken));

    /// <summary>
    /// Entrada → especificação. Na edição, o que não veio fica como está. O endereço segue a regra do Nest:
    /// o informado, senão o derivado do NOVO nome, senão o atual.
    /// </summary>
    private static CampaignSpec Spec(CampaignInput i, Campaign? current)
    {
        var slug = !string.IsNullOrWhiteSpace(i.Slug) ? i.Slug
            : current is null ? null
            : i.Name is not null ? CatalogSlug.Slugify(i.Name)
            : current.Slug;
        return new CampaignSpec(
            i.Name ?? current?.Name ?? string.Empty, slug, i.Published ?? current?.Published ?? false,
            Date(i.StartsAt) ?? current?.StartsAt ?? default, Date(i.EndsAt) ?? current?.EndsAt ?? default,
            i.HeroTitle ?? current?.HeroTitle ?? string.Empty, i.HeroSubtitle ?? current?.HeroSubtitle ?? string.Empty,
            i.HeroImage ?? current?.HeroImage ?? string.Empty, i.CtaLabel ?? current?.CtaLabel ?? string.Empty,
            i.CtaHref ?? current?.CtaHref ?? string.Empty, i.AccentColor ?? current?.AccentColor ?? string.Empty,
            i.AnnouncementText ?? current?.AnnouncementText ?? string.Empty, i.ShowCountdown ?? current?.ShowCountdown ?? false,
            i.CollectionTitle ?? current?.CollectionTitle ?? string.Empty,
            i.ProductIds is null ? current?.ProductIds ?? [] : [.. i.ProductIds.Select(Guid.Parse)],
            i.Layout ?? current?.Layout ?? CampaignLayouts.Default);
    }

    private static DateTimeOffset? Date(string? value) =>
        value is not null && CampaignInputValidatorBase.TryParseIso(value, out var date) ? date : null;
}
