using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Storefront;

// ── Vitrines de exemplo da landing da plataforma (recurso GLOBAL, gestão do superadmin) ──

public sealed record ShowcaseItemResponse(string Id, string StoreName, string ImageUrl, string MobileImageUrl, string Url, int Order, bool Active, string CreatedAt, string UpdatedAt)
{
    public static ShowcaseItemResponse From(ShowcaseItem s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id.ToString(), s.StoreName, s.ImageUrl, s.MobileImageUrl, s.Url, s.Order, s.Active, CatalogMapping.Iso(s.CreatedAt), CatalogMapping.Iso(s.UpdatedAt));
    }
}

public sealed record ShowcaseItemList(IReadOnlyList<ShowcaseItemResponse> Items);

public sealed record ShowcaseItemEnvelope(ShowcaseItemResponse Item);

public sealed record ShowcaseInput(string? StoreName, string? ImageUrl, string? MobileImageUrl, string? Url, int? Order, bool? Active);

public sealed record ListShowcaseQuery(bool OnlyActive) : IQuery<ShowcaseItemList>;

public sealed record CreateShowcaseItemCommand(ShowcaseInput Input) : ICommand<ShowcaseItemEnvelope>;

public sealed record UpdateShowcaseItemCommand(Guid Id, ShowcaseInput Input) : ICommand<ShowcaseItemEnvelope>;

public sealed record DeleteShowcaseItemCommand(Guid Id) : ICommand<bool>;

internal abstract class ShowcaseInputValidatorBase : AbstractValidator<ShowcaseInput>
{
    protected ShowcaseInputValidatorBase(bool partial)
    {
        RuleFor(x => x.StoreName).NotEmpty().Length(2, 120).When(x => !partial || x.StoreName is not null);
        RuleFor(x => x.ImageUrl).NotEmpty().MaximumLength(500).When(x => !partial || x.ImageUrl is not null);
        RuleFor(x => x.MobileImageUrl).MaximumLength(500);
        RuleFor(x => x.Url).MaximumLength(200);
    }
}

internal sealed class CreateShowcaseValidator : AbstractValidator<CreateShowcaseItemCommand>
{
    public CreateShowcaseValidator() => RuleFor(x => x.Input).SetValidator(new FullShowcaseValidator());

    private sealed class FullShowcaseValidator() : ShowcaseInputValidatorBase(partial: false);
}

internal sealed class UpdateShowcaseValidator : AbstractValidator<UpdateShowcaseItemCommand>
{
    public UpdateShowcaseValidator() => RuleFor(x => x.Input).SetValidator(new PartialShowcaseValidator());

    private sealed class PartialShowcaseValidator() : ShowcaseInputValidatorBase(partial: true);
}

internal sealed class ShowcaseHandlers(IStorefrontStore store, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<ListShowcaseQuery, ShowcaseItemList>,
      ICommandHandler<CreateShowcaseItemCommand, ShowcaseItemEnvelope>,
      ICommandHandler<UpdateShowcaseItemCommand, ShowcaseItemEnvelope>,
      ICommandHandler<DeleteShowcaseItemCommand, bool>
{
    public async Task<Result<ShowcaseItemList>> Handle(ListShowcaseQuery request, CancellationToken cancellationToken) =>
        new ShowcaseItemList([.. (await store.ListShowcaseAsync(request.OnlyActive, cancellationToken)).Select(ShowcaseItemResponse.From)]);

    public async Task<Result<ShowcaseItemEnvelope>> Handle(CreateShowcaseItemCommand request, CancellationToken cancellationToken)
    {
        var i = request.Input;
        var item = new ShowcaseItem(i.StoreName!, i.ImageUrl!, i.MobileImageUrl ?? string.Empty, i.Url ?? string.Empty, i.Order ?? 0, i.Active ?? true, clock.GetUtcNow());
        store.Add(item);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new ShowcaseItemEnvelope(ShowcaseItemResponse.From(item));
    }

    public async Task<Result<ShowcaseItemEnvelope>> Handle(UpdateShowcaseItemCommand request, CancellationToken cancellationToken)
    {
        var item = await store.GetShowcaseAsync(request.Id, cancellationToken);
        if (item is null)
        {
            return ShowcaseItem.NotFound;
        }

        var i = request.Input;
        item.Update(i.StoreName ?? item.StoreName, i.ImageUrl ?? item.ImageUrl, i.MobileImageUrl ?? item.MobileImageUrl, i.Url ?? item.Url,
            i.Order ?? item.Order, i.Active ?? item.Active, clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new ShowcaseItemEnvelope(ShowcaseItemResponse.From(item));
    }

    public async Task<Result<bool>> Handle(DeleteShowcaseItemCommand request, CancellationToken cancellationToken)
    {
        var item = await store.GetShowcaseAsync(request.Id, cancellationToken);
        if (item is null)
        {
            return ShowcaseItem.NotFound;
        }

        store.Remove(item);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}

// ── Pontos de retirada ──

public sealed record PickupPointResponse(
    string Id, string Name, string Street, string Number, string Complement, string Neighborhood, string City, string State, string ZipCode,
    string Hours, bool IsActive, string CreatedAt, string UpdatedAt)
{
    public static PickupPointResponse From(PickupPoint p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id.ToString(), p.Name, p.Street, p.Number, p.Complement, p.Neighborhood, p.City, p.State, p.ZipCode, p.Hours, p.IsActive,
            CatalogMapping.Iso(p.CreatedAt), CatalogMapping.Iso(p.UpdatedAt));
    }
}

public sealed record PickupPointList(IReadOnlyList<PickupPointResponse> PickupPoints);

public sealed record PickupPointEnvelope(PickupPointResponse PickupPoint);

public sealed record PickupPointInput(
    string? Name, string? Street, string? Number, string? Complement, string? Neighborhood, string? City, string? State, string? ZipCode,
    string? Hours, bool? IsActive);

public sealed record ListPickupPointsQuery(bool OnlyActive) : IQuery<PickupPointList>;

public sealed record CreatePickupPointCommand(PickupPointInput Input) : ICommand<PickupPointEnvelope>;

public sealed record UpdatePickupPointCommand(Guid Id, PickupPointInput Input) : ICommand<PickupPointEnvelope>;

public sealed record DeletePickupPointCommand(Guid Id) : ICommand<bool>;

internal abstract partial class PickupPointInputValidatorBase : AbstractValidator<PickupPointInput>
{
    protected PickupPointInputValidatorBase(bool partial)
    {
        RuleFor(x => x.Name).NotEmpty().MinimumLength(2).When(x => !partial || x.Name is not null);
        RuleFor(x => x.Street).NotEmpty().MinimumLength(2).When(x => !partial || x.Street is not null);
        RuleFor(x => x.Number).NotEmpty().When(x => !partial || x.Number is not null);
        RuleFor(x => x.Neighborhood).NotEmpty().MinimumLength(2).When(x => !partial || x.Neighborhood is not null);
        RuleFor(x => x.City).NotEmpty().MinimumLength(2).When(x => !partial || x.City is not null);
        RuleFor(x => x.State).NotEmpty().MinimumLength(2).When(x => !partial || x.State is not null);
        RuleFor(x => x.ZipCode).NotEmpty().Matches(Cep()).When(x => !partial || x.ZipCode is not null).WithMessage("CEP inválido. Use o formato 00000-000.");
    }

    [GeneratedRegex(@"^\d{5}-?\d{3}$")]
    private static partial Regex Cep();
}

internal sealed class CreatePickupPointValidator : AbstractValidator<CreatePickupPointCommand>
{
    public CreatePickupPointValidator() => RuleFor(x => x.Input).SetValidator(new Full());

    private sealed class Full() : PickupPointInputValidatorBase(partial: false);
}

internal sealed class UpdatePickupPointValidator : AbstractValidator<UpdatePickupPointCommand>
{
    public UpdatePickupPointValidator() => RuleFor(x => x.Input).SetValidator(new Partial());

    private sealed class Partial() : PickupPointInputValidatorBase(partial: true);
}

internal sealed class PickupPointHandlers(IStorefrontStore store, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<ListPickupPointsQuery, PickupPointList>,
      ICommandHandler<CreatePickupPointCommand, PickupPointEnvelope>,
      ICommandHandler<UpdatePickupPointCommand, PickupPointEnvelope>,
      ICommandHandler<DeletePickupPointCommand, bool>
{
    public async Task<Result<PickupPointList>> Handle(ListPickupPointsQuery request, CancellationToken cancellationToken) =>
        new PickupPointList([.. (await store.ListPickupPointsAsync(request.OnlyActive, cancellationToken)).Select(PickupPointResponse.From)]);

    public async Task<Result<PickupPointEnvelope>> Handle(CreatePickupPointCommand request, CancellationToken cancellationToken)
    {
        var i = request.Input;
        var point = new PickupPoint(tenantContext.RequiredTenantId,
            new PickupPointSpec(i.Name!, i.Street!, i.Number!, i.Complement ?? string.Empty, i.Neighborhood!, i.City!, i.State!, i.ZipCode!, i.Hours ?? string.Empty, i.IsActive ?? true),
            clock.GetUtcNow());
        store.Add(point);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new PickupPointEnvelope(PickupPointResponse.From(point));
    }

    public async Task<Result<PickupPointEnvelope>> Handle(UpdatePickupPointCommand request, CancellationToken cancellationToken)
    {
        var point = await store.GetPickupPointAsync(request.Id, cancellationToken);
        if (point is null)
        {
            return PickupPoint.NotFound;
        }

        var i = request.Input;
        point.Update(new PickupPointSpec(i.Name ?? point.Name, i.Street ?? point.Street, i.Number ?? point.Number, i.Complement ?? point.Complement,
            i.Neighborhood ?? point.Neighborhood, i.City ?? point.City, i.State ?? point.State, i.ZipCode ?? point.ZipCode, i.Hours ?? point.Hours,
            i.IsActive ?? point.IsActive), clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new PickupPointEnvelope(PickupPointResponse.From(point));
    }

    public async Task<Result<bool>> Handle(DeletePickupPointCommand request, CancellationToken cancellationToken)
    {
        var point = await store.GetPickupPointAsync(request.Id, cancellationToken);
        if (point is null)
        {
            return PickupPoint.NotFound;
        }

        store.Remove(point);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
