using System.Text.Json.Serialization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Ordering;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Storefront;

/// <summary>
/// Avaliação como o Nest devolve. <see cref="CustomerEmail"/> só vai para a equipe (ADR 0017): no Nest a lista
/// pública vazava o e-mail de quem avaliou.
/// </summary>
public sealed record ReviewResponse(
    string Id, string ProductId, string OrderId, string CustomerName, int Rating, string Text, string? PhotoUrl, string Occasion,
    int PointsAwarded, bool IsApproved, string AdminReply, bool IsPinned, string CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CustomerEmail = null)
{
    public static ReviewResponse From(Review r, bool forStaff)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new(r.Id.ToString(), r.ProductId.ToString(), r.OrderId?.ToString() ?? string.Empty, r.CustomerName, r.Rating, r.Text, r.PhotoUrl,
            r.Occasion, r.PointsAwarded, r.IsApproved, r.AdminReply, r.IsPinned, CatalogMapping.Iso(r.CreatedAt), forStaff ? r.CustomerEmail : null);
    }
}

public sealed record ReviewEnvelope(ReviewResponse Review);

/// <summary><c>review</c> nulo quando a loja ainda não tem avaliação aprovada com texto.</summary>
public sealed record FeaturedReviewResponse(ReviewResponse? Review);

public sealed record ProductReviewsResponse(
    IReadOnlyList<ReviewResponse> Reviews, int Total, int Page, int Limit, int Pages, IReadOnlyList<OccasionFacet> OccasionFacets, decimal Average, int Count);

public sealed record ReviewStatsResponse(decimal Average, int Count);

public sealed record ReviewPage(IReadOnlyList<ReviewResponse> Reviews, int Total, int Page, int Limit, int Pages);

public sealed record ReviewableItem(string ProductId, string Name, string? VariantLabel, bool Reviewed);

public sealed record OccasionOption(string Value, string Label);

public sealed record OrderForReviewResponse(string OrderId, string CustomerName, bool Deliverable, IReadOnlyList<ReviewableItem> Items, IReadOnlyList<OccasionOption> Occasions);

public sealed record CreateReviewInput(string? ProductId, string? OrderId, string? AccessToken, int? Rating, string? Text, string? PhotoUrl, string? Occasion);

public sealed record CreateReviewCommand(CreateReviewInput Input) : ICommand<ReviewEnvelope>;

public sealed record GetOrderForReviewQuery(string OrderId, string? Token) : IQuery<OrderForReviewResponse>;

public sealed record GetProductReviewsQuery(string ProductId, int Page, int Limit, string? Occasion) : IQuery<ProductReviewsResponse>;

public sealed record GetReviewStatsQuery(string ProductId) : IQuery<ReviewStatsResponse>;

public sealed record GetFeaturedReviewQuery : IQuery<FeaturedReviewResponse>;

public sealed record ListModerationReviewsQuery(bool Approved, int Page, int Limit) : IQuery<ReviewPage>;

public sealed record ApproveReviewCommand(Guid Id) : ICommand<ReviewEnvelope>;

public sealed record ReplyReviewCommand(Guid Id, string? Reply) : ICommand<ReviewEnvelope>;

public sealed record PinReviewCommand(Guid Id, bool Pinned) : ICommand<ReviewEnvelope>;

public sealed record DeleteReviewCommand(Guid Id) : ICommand;

internal sealed class CreateReviewValidator : AbstractValidator<CreateReviewCommand>
{
    public CreateReviewValidator()
    {
        RuleFor(x => x.Input.ProductId).NotEmpty().MinimumLength(2);
        RuleFor(x => x.Input.OrderId).NotEmpty().MinimumLength(2);
        RuleFor(x => x.Input.AccessToken).NotEmpty().MinimumLength(8);
        RuleFor(x => x.Input.Rating).NotNull().InclusiveBetween(1, 5);
        RuleFor(x => x.Input.Text).MaximumLength(1000);
        RuleFor(x => x.Input.PhotoUrl).Must(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            .When(x => !string.IsNullOrEmpty(x.Input.PhotoUrl)).WithMessage("photoUrl deve ser uma URL válida.");
        RuleFor(x => x.Input.Occasion).Must(ReviewOccasions.IsValid).When(x => x.Input.Occasion is not null).WithMessage("Ocasião inválida.");
    }
}

internal sealed class ReplyReviewValidator : AbstractValidator<ReplyReviewCommand>
{
    public ReplyReviewValidator() => RuleFor(x => x.Reply).NotEmpty().Length(2, 1000);
}

internal static class ReviewErrors
{
    public static readonly Error OrderNotFound = Error.NotFound("NOT_FOUND", "Pedido não encontrado.");
    public static readonly Error InvalidLink = Error.Forbidden("FORBIDDEN", "Pedido não encontrado ou link inválido.");
    public static readonly Error NotDelivered = Error.Validation("VALIDATION_ERROR", "A avaliação fica disponível depois que o pedido é entregue.");
    public static readonly Error ProductNotInOrder = Error.Validation("VALIDATION_ERROR", "Este produto não faz parte do pedido.");
}

internal sealed class ReviewHandlers(
    IStorefrontStore store, IOrderRepository orders, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock, Loyalty.ReviewLoyalty reviewLoyalty)
    : ICommandHandler<CreateReviewCommand, ReviewEnvelope>,
      IQueryHandler<GetOrderForReviewQuery, OrderForReviewResponse>,
      IQueryHandler<GetProductReviewsQuery, ProductReviewsResponse>,
      IQueryHandler<GetReviewStatsQuery, ReviewStatsResponse>,
      IQueryHandler<GetFeaturedReviewQuery, FeaturedReviewResponse>,
      IQueryHandler<ListModerationReviewsQuery, ReviewPage>,
      ICommandHandler<ApproveReviewCommand, ReviewEnvelope>,
      ICommandHandler<ReplyReviewCommand, ReviewEnvelope>,
      ICommandHandler<PinReviewCommand, ReviewEnvelope>,
      ICommandHandler<DeleteReviewCommand>
{
    /// <summary>
    /// Compra verificada: o pedido existe e o token confere (a mesma capacidade do link de acompanhamento), está
    /// entregue e contém o produto. O nome vem do PEDIDO, nunca do formulário.
    /// </summary>
    public async Task<Result<ReviewEnvelope>> Handle(CreateReviewCommand request, CancellationToken cancellationToken)
    {
        var i = request.Input;
        if (!Guid.TryParse(i.OrderId, out var orderGuid) || !Guid.TryParse(i.ProductId, out var productGuid))
        {
            return ReviewErrors.OrderNotFound;
        }

        var order = await orders.GetAsync(new OrderId(orderGuid), cancellationToken);
        if (order is null || !order.CanBeReadWith(i.AccessToken))
        {
            return ReviewErrors.InvalidLink;
        }

        if (order.Status != OrderStatus.Entregue)
        {
            return ReviewErrors.NotDelivered;
        }

        if (!order.Items.Any(item => item.ProductId.Value == productGuid))
        {
            return ReviewErrors.ProductNotInOrder;
        }

        if (await store.ReviewExistsAsync(orderGuid, productGuid, cancellationToken))
        {
            return Review.Duplicate;
        }

        var review = new Review(tenantContext.RequiredTenantId, productGuid, orderGuid, order.Customer.Name, order.Customer.Email ?? string.Empty,
            i.Rating!.Value, i.Text ?? string.Empty, string.IsNullOrEmpty(i.PhotoUrl) ? null : i.PhotoUrl, i.Occasion ?? string.Empty, clock.GetUtcNow());
        store.Add(review);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Review.Duplicate; // corrida: o índice único (pedido, produto) decidiu
        }

        return new ReviewEnvelope(ReviewResponse.From(review, forStaff: false));
    }

    public async Task<Result<OrderForReviewResponse>> Handle(GetOrderForReviewQuery request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.OrderId, out var orderGuid))
        {
            return ReviewErrors.OrderNotFound;
        }

        var order = await orders.GetAsync(new OrderId(orderGuid), cancellationToken);
        if (order is null || !order.CanBeReadWith(request.Token))
        {
            return ReviewErrors.InvalidLink;
        }

        var reviewed = (await store.ReviewedProductIdsAsync(orderGuid, cancellationToken)).ToHashSet();
        return new OrderForReviewResponse(order.Id.ToString(), order.Customer.Name, order.Status == OrderStatus.Entregue,
            [.. order.Items.Select(item => new ReviewableItem(item.ProductId.ToString(), item.Name, item.VariantLabel, reviewed.Contains(item.ProductId.Value)))],
            [.. ReviewOccasions.All.Select(o => new OccasionOption(o.Value, o.Label))]);
    }

    public async Task<Result<ProductReviewsResponse>> Handle(GetProductReviewsQuery request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.ProductId, out var productId))
        {
            return new ProductReviewsResponse([], 0, request.Page, request.Limit, 0, [], 0, 0);
        }

        var occasion = ReviewOccasions.IsValid(request.Occasion) ? request.Occasion : null;
        var (items, total) = await store.ApprovedReviewsAsync(productId, occasion, request.Page, request.Limit, cancellationToken);
        var (count, average) = await store.ProductStatsAsync(productId, cancellationToken);
        var facets = await store.OccasionFacetsAsync(productId, cancellationToken);
        return new ProductReviewsResponse([.. items.Select(r => ReviewResponse.From(r, false))], total, request.Page, request.Limit,
            (int)Math.Ceiling(total / (double)request.Limit), facets, average, count);
    }

    public async Task<Result<ReviewStatsResponse>> Handle(GetReviewStatsQuery request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.ProductId, out var productId))
        {
            return new ReviewStatsResponse(0, 0);
        }

        var (count, average) = await store.ProductStatsAsync(productId, cancellationToken);
        return new ReviewStatsResponse(average, count);
    }

    public async Task<Result<FeaturedReviewResponse>> Handle(GetFeaturedReviewQuery request, CancellationToken cancellationToken) =>
        new FeaturedReviewResponse(await store.FeaturedReviewAsync(cancellationToken) is { } review ? ReviewResponse.From(review, false) : null);

    public async Task<Result<ReviewPage>> Handle(ListModerationReviewsQuery request, CancellationToken cancellationToken)
    {
        var (items, total) = await store.ModerationListAsync(request.Approved, request.Page, request.Limit, cancellationToken);
        return new ReviewPage([.. items.Select(r => ReviewResponse.From(r, true))], total, request.Page, request.Limit,
            (int)Math.Ceiling(total / (double)request.Limit));
    }

    /// <summary>
    /// Pontos por avaliação são creditados na APROVAÇÃO, não no envio: pagar por conteúdo antes de olhar abre a torneira
    /// de avaliação ruim. Fidelidade é benefício, não requisito da moderação: falhar nos pontos não desfaz a aprovação.
    /// </summary>
    public async Task<Result<ReviewEnvelope>> Handle(ApproveReviewCommand request, CancellationToken cancellationToken)
    {
        var review = await store.GetReviewAsync(request.Id, cancellationToken);
        if (review is null)
        {
            return Review.NotFound;
        }

        var firstApproval = review.Approve();
        await unitOfWork.SaveChangesAsync(cancellationToken);
        if (firstApproval && review.CustomerEmail.Length > 0)
        {
            var points = await reviewLoyalty.AwardAsync(review, cancellationToken);
            if (points > 0)
            {
                review.RecordPoints(points);
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
        }

        return new ReviewEnvelope(ReviewResponse.From(review, forStaff: true));
    }

    public Task<Result<ReviewEnvelope>> Handle(ReplyReviewCommand request, CancellationToken cancellationToken) =>
        ChangeAsync(request.Id, r => r.Reply(request.Reply!), cancellationToken);

    public Task<Result<ReviewEnvelope>> Handle(PinReviewCommand request, CancellationToken cancellationToken) =>
        ChangeAsync(request.Id, r => r.Pin(request.Pinned), cancellationToken);

    public async Task<Result> Handle(DeleteReviewCommand request, CancellationToken cancellationToken)
    {
        var review = await store.GetReviewAsync(request.Id, cancellationToken);
        if (review is null)
        {
            return Review.NotFound;
        }

        store.Remove(review);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    private async Task<Result<ReviewEnvelope>> ChangeAsync(Guid id, Action<Review> change, CancellationToken cancellationToken)
    {
        var review = await store.GetReviewAsync(id, cancellationToken);
        if (review is null)
        {
            return Review.NotFound;
        }

        change(review);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new ReviewEnvelope(ReviewResponse.From(review, forStaff: true));
    }
}
