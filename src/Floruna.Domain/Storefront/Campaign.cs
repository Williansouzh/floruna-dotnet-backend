using Floruna.Domain.Catalog;
using Floruna.SharedKernel;

namespace Floruna.Domain.Storefront;

/// <summary>Estado DERIVADO (nunca gravado): o painel mostra e a vitrine filtra.</summary>
public static class CampaignStates
{
    public const string Draft = "draft";
    public const string Scheduled = "scheduled";
    public const string Active = "active";
    public const string Ended = "ended";
}

/// <summary>
/// Como o banner da campanha é desenhado na vitrine. <c>padrao</c> é o banner de sempre (e o que toda campanha
/// anterior continua usando); <c>em_flor</c> é o hero com buquê recortado, gradiente derivado do accent e pétalas.
/// </summary>
public static class CampaignLayouts
{
    public const string Default = "padrao";
    public const string EmFlor = "em_flor";
    public const string FlorCentro = "flor_centro";
    public const string FlorCheia = "flor_cheia";
    public const string FlorEditorial = "flor_editorial";
    public const string FlorSlides = "flor_slides";

    /// <summary>Layouts "em flor": o mesmo gradiente/pétalas, com composições diferentes. Cabem em varchar(20).</summary>
    public static readonly IReadOnlyList<string> All = [Default, EmFlor, FlorCentro, FlorCheia, FlorEditorial, FlorSlides];

    public static bool IsValid(string? layout) => layout is not null && All.Contains(layout);
}

public sealed record CampaignSpec(
    string Name, string? Slug, bool Published, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    string HeroTitle, string HeroSubtitle, string HeroImage, string CtaLabel, string CtaHref, string AccentColor,
    string AnnouncementText, bool ShowCountdown, string CollectionTitle, IReadOnlyList<Guid> ProductIds,
    string Layout = CampaignLayouts.Default);

/// <summary>
/// Campanha sazonal da loja (contrato do Nest: <c>campaigns</c>). <c>Published</c> é a intenção do lojista;
/// as datas decidem QUANDO ela vale, então não há cron para ligar/desligar.
/// </summary>
public sealed class Campaign : AggregateRoot<Guid>, ITenantOwned
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Campanha não encontrada.");
    public static readonly Error SlugTaken = Error.Conflict("CONFLICT", "Já existe uma campanha com este endereço.");
    public static readonly Error InvalidLayout = Error.Validation("VALIDATION_ERROR", "Layout de campanha inválido.", ["Layout de campanha inválido."]);
    public static readonly Error EndBeforeStart = Error.Validation("VALIDATION_ERROR", "A data de término deve ser após o início.", ["A data de término deve ser após o início."]);

    private readonly List<Guid> _productIds = [];

    private Campaign()
        : base(Guid.Empty)
    {
        Name = Slug = HeroTitle = HeroSubtitle = HeroImage = CtaLabel = CtaHref = AccentColor = AnnouncementText = CollectionTitle = string.Empty;
        Layout = CampaignLayouts.Default;
    }

    private Campaign(TenantId tenantId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Name = Slug = HeroTitle = HeroSubtitle = HeroImage = CtaLabel = CtaHref = AccentColor = AnnouncementText = CollectionTitle = string.Empty;
        Layout = CampaignLayouts.Default;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Name { get; private set; }

    public string Slug { get; private set; }

    public bool Published { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    public DateTimeOffset EndsAt { get; private set; }

    public string HeroTitle { get; private set; }

    public string HeroSubtitle { get; private set; }

    public string HeroImage { get; private set; }

    public string CtaLabel { get; private set; }

    /// <summary>Vazio = o botão leva à coleção da campanha.</summary>
    public string CtaHref { get; private set; }

    /// <summary>Hex; vazio = mantém o accent do tema.</summary>
    public string AccentColor { get; private set; }

    public string AnnouncementText { get; private set; }

    public bool ShowCountdown { get; private set; }

    public string CollectionTitle { get; private set; }

    /// <summary>Desenho do banner (<see cref="CampaignLayouts"/>). Campanhas anteriores ficam em <c>padrao</c>.</summary>
    public string Layout { get; private set; }

    /// <summary>Produtos curados, ORDEM preservada.</summary>
    public IReadOnlyList<Guid> ProductIds => _productIds.AsReadOnly();

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public string State(DateTimeOffset now)
    {
        if (!Published)
        {
            return CampaignStates.Draft;
        }

        if (now < StartsAt)
        {
            return CampaignStates.Scheduled;
        }

        return now > EndsAt ? CampaignStates.Ended : CampaignStates.Active;
    }

    /// <summary>Publicada e AGORA dentro da janela (extremos inclusos, como no Nest).</summary>
    public bool IsActiveNow(DateTimeOffset now) => Published && now >= StartsAt && now <= EndsAt;

    public static Result<Campaign> Create(TenantId tenantId, CampaignSpec spec, DateTimeOffset now)
    {
        var campaign = new Campaign(tenantId, now);
        var applied = campaign.Apply(spec, now);
        return applied.IsFailure ? applied.Error : campaign;
    }

    public Result Update(CampaignSpec spec, DateTimeOffset now) => Apply(spec, now);

    private Result Apply(CampaignSpec spec, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.EndsAt <= spec.StartsAt)
        {
            return EndBeforeStart;
        }

        if (!CampaignLayouts.IsValid(spec.Layout))
        {
            return InvalidLayout;
        }

        var slug = CatalogSlug.FromInputOrName(spec.Slug, spec.Name);
        if (slug.IsFailure)
        {
            return slug.Error;
        }

        (Name, Slug, Published, StartsAt, EndsAt) = (spec.Name.Trim(), slug.Value.Value, spec.Published, spec.StartsAt.ToUniversalTime(), spec.EndsAt.ToUniversalTime());
        (HeroTitle, HeroSubtitle, HeroImage, CtaLabel, CtaHref) = (spec.HeroTitle, spec.HeroSubtitle, spec.HeroImage, spec.CtaLabel, spec.CtaHref);
        (AccentColor, AnnouncementText, ShowCountdown, CollectionTitle, Layout) = (spec.AccentColor, spec.AnnouncementText, spec.ShowCountdown, spec.CollectionTitle, spec.Layout);
        _productIds.Clear();
        _productIds.AddRange(spec.ProductIds);
        UpdatedAt = now;
        return Result.Success();
    }
}
