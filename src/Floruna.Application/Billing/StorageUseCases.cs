using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Tenants;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Billing;

/// <summary>Teto defensivo por reserva: uma imagem normalizada nunca chega perto disto.</summary>
public static class StorageLimits
{
    public const long MaxReserveBytes = 64L * 1024 * 1024;
}

public sealed record StorageReserveResponse(string Status, long UsedBytes, long QuotaBytes);

public sealed record StorageReleaseResponse(long UsedBytes);

/// <summary>
/// <c>POST /storage/reserve</c>: reserva atômica de cota para um upload. A cota vem do plano EFETIVO da loja (o cliente
/// nunca a informa). <c>needs-init</c> pede que o BFF meça o uso real UMA vez e reenvie como semente.
/// </summary>
public sealed record ReserveStorageCommand(long Bytes, long? SeedUsedBytes) : ICommand<StorageReserveResponse>;

internal sealed class ReserveStorageValidator : AbstractValidator<ReserveStorageCommand>
{
    public ReserveStorageValidator()
    {
        RuleFor(x => x.Bytes).InclusiveBetween(1, StorageLimits.MaxReserveBytes).WithMessage("bytes deve estar entre 1 e 67108864.");
        RuleFor(x => x.SeedUsedBytes).GreaterThanOrEqualTo(0).When(x => x.SeedUsedBytes is not null).WithMessage("seedUsedBytes deve ser maior ou igual a 0.");
    }
}

internal sealed class ReserveStorageHandler(ITenantContext context, ITenantRepository tenants, IStorageUsageStore store, TimeProvider clock)
    : ICommandHandler<ReserveStorageCommand, StorageReserveResponse>
{
    public async Task<Result<StorageReserveResponse>> Handle(ReserveStorageCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        var quota = PlanCatalog.For(tenant.EffectivePlan(now)).MaxStorageBytes;
        var (status, used) = await store.ReserveAsync(request.Bytes, quota, request.SeedUsedBytes, now, cancellationToken);
        return new StorageReserveResponse(status switch
        {
            StorageReserveStatus.Ok => "ok",
            StorageReserveStatus.NeedsInit => "needs-init",
            _ => "exceeded",
        }, used, quota);
    }
}

/// <summary><c>POST /storage/release</c>: devolve bytes reservados quando o upload falha depois da reserva.</summary>
public sealed record ReleaseStorageCommand(long Bytes) : ICommand<StorageReleaseResponse>;

internal sealed class ReleaseStorageValidator : AbstractValidator<ReleaseStorageCommand>
{
    public ReleaseStorageValidator() =>
        RuleFor(x => x.Bytes).InclusiveBetween(1, StorageLimits.MaxReserveBytes).WithMessage("bytes deve estar entre 1 e 67108864.");
}

internal sealed class ReleaseStorageHandler(IStorageUsageStore store, TimeProvider clock) : ICommandHandler<ReleaseStorageCommand, StorageReleaseResponse>
{
    public async Task<Result<StorageReleaseResponse>> Handle(ReleaseStorageCommand request, CancellationToken cancellationToken) =>
        new StorageReleaseResponse(await store.ReleaseAsync(request.Bytes, clock.GetUtcNow(), cancellationToken));
}
