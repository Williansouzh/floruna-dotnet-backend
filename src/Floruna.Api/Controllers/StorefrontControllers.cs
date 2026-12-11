using System.Text.Json;
using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Storefront;
using Floruna.Application.Tenants;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record CampaignRequest(
    string? Name, string? Slug, bool? Published, string? StartsAt, string? EndsAt, string? HeroTitle, string? HeroSubtitle, string? HeroImage,
    string? CtaLabel, string? CtaHref, string? AccentColor, string? AnnouncementText, bool? ShowCountdown, string? CollectionTitle,
    IReadOnlyList<string>? ProductIds)
{
    public CampaignInput ToInput() => new(Name, Slug, Published, StartsAt, EndsAt, HeroTitle, HeroSubtitle, HeroImage, CtaLabel, CtaHref,
        AccentColor, AnnouncementText, ShowCountdown, CollectionTitle, ProductIds);
}

public sealed record GenerateCampaignCopyRequest(string? Name);

/// <summary>Campanhas sazonais (<c>/campaigns</c>); a ativa e a landing por slug são públicas.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/campaigns")]
public sealed class CampaignsController(ISender sender) : ApiController
{
    /// <summary>Chamada a cada visita à home: a campanha que veste a vitrine agora (ou <c>{campaign:null, products:[]}</c>).</summary>
    [HttpGet("active")]
    [AllowAnonymous]
    public async Task<IActionResult> Active(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetActiveCampaignQuery(), cancellationToken), Ok);

    [HttpGet("slug/{slug}")]
    [AllowAnonymous]
    public async Task<IActionResult> BySlug(string slug, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCampaignBySlugQuery(slug), cancellationToken), Ok);

    /// <summary>Gera hero, faixa e título da coleção da campanha por IA (503 quando a plataforma não tem a credencial).</summary>
    [HttpPost("copy")]
    [Authorize(Roles = Roles.Admins)]
    [EnableRateLimiting(RateLimitingSetup.AuthPolicy)]
    [ProducesResponseType<CampaignCopy>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Copy(GenerateCampaignCopyRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new GenerateCampaignCopyCommand(body.Name), cancellationToken), Ok);
    }

    [HttpGet]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListCampaignsQuery(), cancellationToken), Ok);

    [HttpGet("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCampaignQuery(id), cancellationToken), Ok);

    [HttpPost]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Create(CampaignRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateCampaignCommand(body.ToInput()), cancellationToken), c => StatusCode(StatusCodes.Status201Created, c));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Update(Guid id, CampaignRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateCampaignCommand(id, body.ToInput()), cancellationToken), Ok);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DeleteCampaignCommand(id), cancellationToken), _ => Ok(new { success = true }));
}

public sealed record CreateReviewRequest(string? ProductId, string? OrderId, string? AccessToken, int? Rating, string? Text, string? PhotoUrl, string? Occasion);

public sealed record ReplyReviewRequest(string? Reply);

public sealed record ReviewQueryParameters(int? Page, int? Limit, string? Occasion)
{
    public int SafePage => Math.Max(1, Page ?? 1);

    public int SafeLimit => Math.Clamp(Limit ?? 20, 1, 100);
}

/// <summary>Avaliações de compra verificada (<c>/reviews</c>).</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/reviews")]
public sealed class ReviewsController(ISender sender) : ApiController
{
    [HttpPost]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.CheckoutPolicy)]
    public async Task<IActionResult> Create(CreateReviewRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var input = new CreateReviewInput(body.ProductId, body.OrderId, body.AccessToken, body.Rating, body.Text, body.PhotoUrl, body.Occasion);
        return FromResult(await sender.Send(new CreateReviewCommand(input), cancellationToken), r => StatusCode(StatusCodes.Status201Created, r));
    }

    /// <summary>Itens avaliáveis do pedido; autenticado pelo token do link de acompanhamento.</summary>
    [HttpGet("order/{orderId}")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.CheckoutPolicy)]
    public async Task<IActionResult> OrderForReview(string orderId, [FromQuery] string? token, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetOrderForReviewQuery(orderId, token), cancellationToken), Ok);

    [HttpGet("product/{productId}")]
    [AllowAnonymous]
    public async Task<IActionResult> ByProduct(string productId, [FromQuery] ReviewQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new GetProductReviewsQuery(productId, query.SafePage, query.SafeLimit, query.Occasion), cancellationToken), Ok);
    }

    [HttpGet("product/{productId}/stats")]
    [AllowAnonymous]
    public async Task<IActionResult> Stats(string productId, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetReviewStatsQuery(productId), cancellationToken), Ok);

    /// <summary>Depoimento da home: a melhor avaliação aprovada com texto.</summary>
    [HttpGet("featured")]
    [AllowAnonymous]
    public async Task<IActionResult> Featured(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFeaturedReviewQuery(), cancellationToken), Ok);

    [HttpGet("pending")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Pending([FromQuery] PageParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListModerationReviewsQuery(false, query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    [HttpGet("approved")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Approved([FromQuery] PageParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListModerationReviewsQuery(true, query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    [HttpPatch("{id:guid}/approve")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ApproveReviewCommand(id), cancellationToken), Ok);

    [HttpPatch("{id:guid}/reply")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Reply(Guid id, ReplyReviewRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ReplyReviewCommand(id, body.Reply), cancellationToken), Ok);
    }

    /// <summary>Fixa/desafixa. Como no Nest, só <c>"pinned": false</c> desafixa (corpo vazio fixa).</summary>
    [HttpPatch("{id:guid}/pin")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Pin(Guid id, [FromBody] JsonElement? body, CancellationToken cancellationToken)
    {
        var pinned = !(body is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("pinned", out var value) && value.ValueKind == JsonValueKind.False);
        return FromResult(await sender.Send(new PinReviewCommand(id, pinned), cancellationToken), Ok);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DeleteReviewCommand(id), cancellationToken));
}

public sealed record ShowcaseRequest(string? StoreName, string? ImageUrl, string? MobileImageUrl, string? Url, int? Order, bool? Active)
{
    public ShowcaseInput ToInput() => new(StoreName, ImageUrl, MobileImageUrl, Url, Order, Active);
}

/// <summary>Vitrines de exemplo da landing da plataforma (<c>/showcase</c>); a gestão é do superadmin.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/showcase")]
public sealed class ShowcaseController(ISender sender) : ApiController
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Public(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListShowcaseQuery(true), cancellationToken), Ok);

    [HttpGet("all")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> All(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListShowcaseQuery(false), cancellationToken), Ok);

    [HttpPost]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Create(ShowcaseRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateShowcaseItemCommand(body.ToInput()), cancellationToken), i => StatusCode(StatusCodes.Status201Created, i));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Update(Guid id, ShowcaseRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateShowcaseItemCommand(id, body.ToInput()), cancellationToken), Ok);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DeleteShowcaseItemCommand(id), cancellationToken), _ => Ok(new { success = true }));
}

public sealed record PickupPointRequest(
    string? Name, string? Street, string? Number, string? Complement, string? Neighborhood, string? City, string? State, string? ZipCode,
    string? Hours, bool? IsActive)
{
    public PickupPointInput ToInput() => new(Name, Street, Number, Complement, Neighborhood, City, State, ZipCode, Hours, IsActive);
}

/// <summary>Pontos de retirada (<c>/pickup-points</c>); a lista ativa é pública (checkout).</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/pickup-points")]
public sealed class PickupPointsController(ISender sender) : ApiController
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Active(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListPickupPointsQuery(true), cancellationToken), Ok);

    [HttpGet("manage")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Manage(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListPickupPointsQuery(false), cancellationToken), Ok);

    [HttpPost]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Create(PickupPointRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreatePickupPointCommand(body.ToInput()), cancellationToken), p => StatusCode(StatusCodes.Status201Created, p));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Update(Guid id, PickupPointRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdatePickupPointCommand(id, body.ToInput()), cancellationToken), Ok);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DeletePickupPointCommand(id), cancellationToken), _ => Ok(new { success = true }));
}

public sealed record DeliverySlotsQueryParameters(string? Date, string? ZipCode);

/// <summary>Leituras públicas da vitrine: números da loja, arranjo do dia e janelas de entrega.</summary>
public sealed class StorefrontReadsController(ISender sender) : ApiController
{
    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/storefront-stats")]
    [AllowAnonymous]
    public async Task<IActionResult> Stats(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetStorefrontStatsQuery(), cancellationToken), Ok);

    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/daily-pick")]
    [AllowAnonymous]
    public async Task<IActionResult> DailyPick(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetDailyPickQuery(), cancellationToken), Ok);

    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/delivery-slots")]
    [AllowAnonymous]
    public async Task<IActionResult> DeliverySlots([FromQuery] DeliverySlotsQueryParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new GetDeliverySlotsQuery(query.Date, query.ZipCode), cancellationToken), Ok);
    }

    [HttpGet(Contracts.ApiVersion.RoutePrefix + "/customers/me")]
    [Authorize(Roles = Roles.Customer)]
    public async Task<IActionResult> CustomerMe(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetMyCustomerProfileQuery(CurrentUserId), cancellationToken), Ok);
}
