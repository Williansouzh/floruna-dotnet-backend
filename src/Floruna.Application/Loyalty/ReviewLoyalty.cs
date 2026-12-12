using Floruna.Application.Abstractions;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Platform;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Floruna.Application.Loyalty;

/// <summary>Pontos por avaliação aprovada (tabela do programa, pelo esforço: texto, texto longo, foto).</summary>
internal sealed partial class ReviewLoyalty(
    ILoyaltyRepository loyalty, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock, ILogger<ReviewLoyalty> logger)
{
    public async Task<int> AwardAsync(Review review, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (tenantContext.Tenant is not { } tenant || !PlanCatalog.For(tenant.EffectivePlan).Allows(PlanFeature.Loyalty))
        {
            return 0;
        }

        var program = await loyalty.GetProgramAsync(cancellationToken);
        if (program is not { Enabled: true })
        {
            return 0;
        }

        var points = program.ReviewPoints.PointsFor(review.Text.Trim().Length, !string.IsNullOrEmpty(review.PhotoUrl));
        if (points <= 0)
        {
            return 0;
        }

        try
        {
            if (await loyalty.FindAsync(review.CustomerEmail, cancellationToken) is null)
            {
                var opened = LoyaltyAccount.Open(review.TenantId, review.CustomerEmail, clock.GetUtcNow());
                opened.RememberName(review.CustomerName);
                loyalty.Add(opened);
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }

            var result = await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                var account = await loyalty.GetForUpdateAsync(review.CustomerEmail, ct);
                var key = LoyaltyKeys.ReviewPoints(review.Id);
                if (account is null || !program.CanAccrue(account) || await loyalty.EntryExistsAsync(key, ct))
                {
                    return Result.Success(0);
                }

                var now = clock.GetUtcNow();
                account.RewardReview(points, program.PointsExpiry(now), key, now);
                loyalty.Track(account);
                await unitOfWork.SaveChangesAsync(ct);
                return Result.Success(points);
            }, cancellationToken);
            return result.IsSuccess ? result.Value : 0;
        }
#pragma warning disable CA1031 // a moderação não pode falhar por causa do benefício
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogAwardFailed(logger, review.Id, ex);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Avaliação {ReviewId} aprovada, mas os pontos não foram creditados")]
    private static partial void LogAwardFailed(ILogger logger, Guid reviewId, Exception exception);
}
