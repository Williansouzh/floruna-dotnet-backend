using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Settings;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Logging;

namespace Floruna.Application.Inventory;

/// <summary>Fonte de verdade do estoque na loja (<c>product</c> é o legado; <c>balance</c> põe saldo e reservas no comando).</summary>
public static class InventorySources
{
    public const string Product = "product";
    public const string Balance = "balance";

    public static bool IsValid(string? source) => source is Product or Balance;
}

/// <summary>Pré-condições do cutover (<c>GET /inventory-source</c>), medidas e não declaradas.</summary>
public sealed record CutoverReadiness(string Source, bool Ready, IReadOnlyList<string> Blockers, string? LastRunAt, int LegacyDivergences, int ProductsWithoutBalance);

public sealed record ProductAvailability(string ProductId, int OnHand, int Reserved, int Available, string Source);

public sealed record ProductAvailabilityList(IReadOnlyList<ProductAvailability> Availability);

/// <summary>Última conferência concluída: quando terminou e quantas diferenças achou.</summary>
public sealed record LastCompletedRun(DateTimeOffset FinishedAt, int Discrepancies);

/// <summary>Leituras do cutover (lado Q).</summary>
public interface IInventorySourceQueries
{
    Task<LastCompletedRun?> LastCompletedRunAsync(CancellationToken cancellationToken);

    /// <summary>Produtos da loja sem linha de estoque (a projeção não os cobre).</summary>
    Task<int> CountProductsWithoutBalanceAsync(CancellationToken cancellationToken);

    /// <summary>Saldo e reservado dos produtos que existem na loja; ids desconhecidos ou de outra loja ficam de fora.</summary>
    Task<IReadOnlyList<(Guid ProductId, int OnHand, int Reserved)>> AvailabilityAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken);
}

public sealed record GetInventorySourceQuery : IQuery<CutoverReadiness>;

public sealed record GetInventoryAvailabilityQuery(string? ProductIds) : IQuery<ProductAvailabilityList>;

public sealed record SwitchInventorySourceCommand(string? Source, string ActorId) : ICommand<CutoverReadiness>;

internal sealed class SwitchInventorySourceValidator : AbstractValidator<SwitchInventorySourceCommand>
{
    public SwitchInventorySourceValidator() =>
        RuleFor(x => x.Source).NotNull().Must(InventorySources.IsValid).WithMessage("source deve ser um de: product, balance");
}

internal sealed class InventorySourceHandlers(
    IInventorySourceQueries queries, IStoreSettingsRepository settings, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock,
    ILogger<InventorySourceHandlers> logger)
    : IQueryHandler<GetInventorySourceQuery, CutoverReadiness>,
      IQueryHandler<GetInventoryAvailabilityQuery, ProductAvailabilityList>,
      ICommandHandler<SwitchInventorySourceCommand, CutoverReadiness>
{
    /// <summary>Mesmo teto do Nest.</summary>
    private const int MaxProducts = 50;

    public async Task<Result<CutoverReadiness>> Handle(GetInventorySourceQuery request, CancellationToken cancellationToken) =>
        await ReadinessAsync(cancellationToken);

    public async Task<Result<ProductAvailabilityList>> Handle(GetInventoryAvailabilityQuery request, CancellationToken cancellationToken)
    {
        var requested = (request.ProductIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(MaxProducts)
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : (Guid?)null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToList();
        var source = await CurrentAsync(cancellationToken);
        var found = (await queries.AvailabilityAsync(requested, cancellationToken)).ToDictionary(r => r.ProductId);

        // Mesma ordem pedida, como o Nest; id repetido sai repetido e id desconhecido é ignorado.
        return new ProductAvailabilityList([.. requested.Where(found.ContainsKey).Select(id =>
        {
            var row = found[id];
            return new ProductAvailability(id.ToString(), row.OnHand, row.Reserved, Math.Max(0, row.OnHand - row.Reserved), source);
        })]);
    }

    public async Task<Result<CutoverReadiness>> Handle(SwitchInventorySourceCommand request, CancellationToken cancellationToken)
    {
        var readiness = await ReadinessAsync(cancellationToken);
        if (request.Source == readiness.Source)
        {
            return readiness;
        }

        // Voltar para `product` nunca é bloqueado.
        if (request.Source == InventorySources.Balance && !readiness.Ready)
        {
            return Error.Conflict("CONFLICT", $"Cutover bloqueado: {string.Join(' ', readiness.Blockers)}");
        }

        var now = clock.GetUtcNow();
        var store = await settings.GetAsync(cancellationToken);
        if (store is null)
        {
            store = StoreSettings.For(tenantContext.RequiredTenantId, now);
            settings.Add(store);
        }

        store.UpdateScalars(new StoreSettingsPatch(InventorySourceOfTruth: request.Source), now);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Fonte de verdade do estoque: {From} -> {To} (por {Actor}).", readiness.Source, request.Source, request.ActorId);
        return await ReadinessAsync(cancellationToken);
    }

    private async Task<string> CurrentAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync(cancellationToken))?.InventorySourceOfTruth ?? InventorySources.Product;

    private async Task<CutoverReadiness> ReadinessAsync(CancellationToken cancellationToken)
    {
        var source = await CurrentAsync(cancellationToken);
        var run = await queries.LastCompletedRunAsync(cancellationToken);
        var withoutBalance = await queries.CountProductsWithoutBalanceAsync(cancellationToken);

        var blockers = new List<string>();
        if (run is null)
        {
            blockers.Add("Nenhuma conferência de estoque concluída.");
        }
        else if (run.Discrepancies > 0)
        {
            blockers.Add($"{run.Discrepancies} divergência(s) entre o saldo e o razão/lotes na última conferência.");
        }

        if (withoutBalance > 0)
        {
            blockers.Add($"{withoutBalance} produto(s) ainda sem saldo projetado.");
        }

        return new CutoverReadiness(
            source, blockers.Count == 0, blockers, run is null ? null : CatalogMapping.Iso(run.FinishedAt), run?.Discrepancies ?? 0, withoutBalance);
    }
}
