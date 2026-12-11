using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Delivery;
using Floruna.Application.Messaging;
using Floruna.Domain.Delivery;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;

namespace Floruna.Application.Storefront;

// ── Números públicos da vitrine ──

public sealed record StorefrontRating(decimal Average, int Count);

public sealed record StorefrontStatsResponse(int DeliveredOrders, int CustomersServed, int ActiveProducts, StorefrontRating Rating);

public sealed record GetStorefrontStatsQuery : IQuery<StorefrontStatsResponse>;

// ── Arranjo do dia ──

/// <summary>Sem arranjo válido agora: <c>{product:null, availableUntil:null}</c>.</summary>
public sealed record DailyPickResponse(ProductResponse? Product, string? AvailableUntil);

public sealed record GetDailyPickQuery : IQuery<DailyPickResponse>;

/// <summary>Define o arranjo do dia (e a hora de corte). Despachado pelo PUT de configurações da loja.</summary>
public sealed record SetDailyPickCommand(Guid? ProductId, int? CutoffHour) : ICommand;

// ── Janelas de entrega da data (vitrine) ──

public sealed record DeliverySlotResponse(string Window, int? Capacity, int Reserved, int? Available, bool Blocked, string CutoffAt, bool Closed);

public sealed record DeliverySlotList(IReadOnlyList<DeliverySlotResponse> DeliverySlots);

public sealed record GetDeliverySlotsQuery(string? Date, string? ZipCode) : IQuery<DeliverySlotList>;

// ── Cliente logado ──

public sealed record CustomerMeResponse(string Id, string Name, string Email, string Phone, string? Locale, string CreatedAt, string UpdatedAt);

public sealed record CustomerEnvelope(CustomerMeResponse Customer);

public sealed record GetMyCustomerProfileQuery(Guid CustomerId) : IQuery<CustomerEnvelope>;

internal sealed class StorefrontReadHandlers(
    IStorefrontStore store, ICatalogQueries catalog, IDeliveryRepository delivery, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetStorefrontStatsQuery, StorefrontStatsResponse>,
      IQueryHandler<GetDailyPickQuery, DailyPickResponse>,
      ICommandHandler<SetDailyPickCommand>,
      IQueryHandler<GetDeliverySlotsQuery, DeliverySlotList>,
      IQueryHandler<GetMyCustomerProfileQuery, CustomerEnvelope>
{
    public async Task<Result<StorefrontStatsResponse>> Handle(GetStorefrontStatsQuery request, CancellationToken cancellationToken)
    {
        var c = await store.CountsAsync(cancellationToken);
        return new StorefrontStatsResponse(c.DeliveredOrders, c.CustomersServed, c.ActiveProducts, new StorefrontRating(c.RatingAverage, c.RatingCount));
    }

    /// <summary>
    /// Vazio (a seção some) quando: nada escolhido, produto fora do ar ou esgotado, ou o horário de corte já passou.
    /// O prazo é REAL (o que decide se dá tempo de entregar hoje), no relógio DA LOJA, não do servidor nem do visitante.
    /// O produto sai sem custo (ADR 0017: o Nest serializava o documento inteiro, com <c>cost</c>).
    /// </summary>
    public async Task<Result<DailyPickResponse>> Handle(GetDailyPickQuery request, CancellationToken cancellationToken)
    {
        var none = new DailyPickResponse(null, null);
        var settings = await store.GetSettingsAsync(cancellationToken);
        if (settings?.DailyPickProductId is not { } productId)
        {
            return none;
        }

        var product = (await StorefrontProducts.ActiveInOrderAsync(catalog, [productId], cancellationToken)).FirstOrDefault();
        if (product is null || product.Stock <= 0)
        {
            return none;
        }

        var now = clock.GetUtcNow();
        var zone = tenantContext.Tenant!.TimeZoneInfo;
        var localToday = TimeZoneInfo.ConvertTime(now, zone).Date.AddHours(settings.CutoffHour);
        var until = new DateTimeOffset(localToday, zone.GetUtcOffset(localToday));
        return until <= now ? none : new DailyPickResponse(product, CatalogMapping.Iso(until));
    }

    public async Task<Result> Handle(SetDailyPickCommand request, CancellationToken cancellationToken)
    {
        var settings = await store.GetSettingsAsync(cancellationToken);
        if (settings is null)
        {
            settings = new StorefrontSettings(tenantContext.RequiredTenantId);
            store.Add(settings);
        }

        var set = settings.Set(request.ProductId, request.CutoffHour);
        if (set.IsFailure)
        {
            return set;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<Result<DeliverySlotList>> Handle(GetDeliverySlotsQuery request, CancellationToken cancellationToken)
    {
        var date = DeliveryErrors.ParseDate(request.Date);
        if (date is not { } day)
        {
            return DeliveryErrors.InvalidDate;
        }

        // CEP inválido não é problema de capacidade: cai na regra sem zona (como no Nest).
        Guid? zoneId = Cep.ToNumber(request.ZipCode) is { } zip ? (await delivery.FindZoneByZipAsync(zip, cancellationToken))?.Id : null;
        var rules = await delivery.RulesForAsync(day, cancellationToken);
        var zoneInfo = tenantContext.Tenant!.TimeZoneInfo;
        var now = clock.GetUtcNow();

        var slots = new List<DeliverySlotResponse>();
        foreach (var window in Enum.GetValues<DeliveryWindow>())
        {
            var policy = DeliveryCalendar.Resolve(rules, day, window, zoneId, zoneInfo);
            var reserved = policy.Open && policy.Capacity is not null ? await delivery.UsedAsync(day, window, policy.ScopeZoneId, cancellationToken) : 0;
            slots.Add(new DeliverySlotResponse(window.ToString().ToLowerInvariant(), policy.Capacity, reserved,
                policy.Capacity is { } capacity ? Math.Max(0, capacity - reserved) : null, !policy.Open, CatalogMapping.Iso(policy.AcceptsUntil), policy.AcceptsUntil <= now));
        }

        return new DeliverySlotList(slots);
    }

    public async Task<Result<CustomerEnvelope>> Handle(GetMyCustomerProfileQuery request, CancellationToken cancellationToken) =>
        await store.GetCustomerAsync(request.CustomerId, cancellationToken) is { } c
            ? new CustomerEnvelope(new CustomerMeResponse(c.Id.ToString(), c.Name, c.Email, c.Phone, null, CatalogMapping.Iso(c.CreatedAt), CatalogMapping.Iso(c.CreatedAt)))
            : Error.NotFound("NOT_FOUND", "Cliente não encontrado.");
}
