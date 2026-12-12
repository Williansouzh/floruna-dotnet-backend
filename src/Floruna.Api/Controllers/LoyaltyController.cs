using System.Security.Claims;
using Floruna.Api.Security;
using Floruna.Application.Loyalty;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record ReviewPointsRequest(int? RatingOnly, int? WithText, int? WithLongText, int? WithPhoto, int? WithPhotoAndLongText, int? LongTextMinLength);

public sealed record CouponAutomationRequest(
    int? AbandonedCartPercent, int? AbandonedCartValidDays, int? WinBackPercent, int? WinBackAfterDays, int? WinBackValidDays,
    int? OccasionPercent, int? OccasionReminderDays, int? OccasionValidDays);

public sealed record CategoryCashbackRequest(string? CategoryId, decimal? Percent);

public sealed record UpdateLoyaltyProgramRequest(
    bool? Enabled, decimal? CashbackPercent, long? CashbackMinRedemption, int? CashbackExpiryDays, string? CouponStackingMode,
    int? MaxTotalDiscountPercent, int? MaxCashbackPercentOfOrder, bool? AllowCashbackWithCoupon, IReadOnlyList<LoyaltyTierDto>? Tiers,
    bool? RequireOptIn = null, int? PointsPerBrl = null, int? PointCentsValue = null, long? PointsMinRedemption = null, int? PointsExpiryDays = null,
    ReviewPointsRequest? ReviewPoints = null, int? ReferralPoints = null, int? ReferralInviteePercent = null,
    IReadOnlyList<CategoryCashbackRequest>? CashbackByCategory = null, CouponAutomationRequest? Automation = null);

public sealed record AdjustLoyaltyRequest(string? Kind, long? Amount, string? Reason, string? IdempotencyKey);

public sealed record PageParameters(int? Page, int? Limit)
{
    public int SafePage => Math.Max(1, Page ?? 1);

    public int SafeLimit => Math.Clamp(Limit ?? 20, 1, 100);
}

[Route(Contracts.ApiVersion.RoutePrefix + "/loyalty")]
public sealed class LoyaltyController(ISender sender) : ApiController
{
    // ── Painel da loja ──

    [HttpGet("program")]
    [Authorize(Roles = Roles.Admins)]
    [RequiresPlanFeature(PlanFeature.Loyalty)]
    public async Task<IActionResult> GetProgram(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetLoyaltyProgramQuery(), cancellationToken), Ok);

    /// <summary>PUT parcial (como o Nest): campo ausente mantém o valor atual.</summary>
    [HttpPut("program")]
    [Authorize(Roles = Roles.Admins)]
    [RequiresPlanFeature(PlanFeature.Loyalty)]
    public async Task<IActionResult> UpdateProgram(UpdateLoyaltyProgramRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var current = await sender.Send(new GetLoyaltyProgramQuery(), cancellationToken);
        if (current.IsFailure)
        {
            return FromResult(current, Ok);
        }

        var p = current.Value.Program;
        var command = new UpdateLoyaltyProgramCommand(
            body.Enabled ?? p.Enabled, body.CashbackPercent ?? p.CashbackPercent, body.CashbackMinRedemption ?? p.CashbackMinRedemption,
            body.CashbackExpiryDays ?? p.CashbackExpiryDays, body.CouponStackingMode ?? p.CouponStackingMode,
            body.MaxTotalDiscountPercent ?? p.MaxTotalDiscountPercent, body.MaxCashbackPercentOfOrder ?? p.MaxCashbackPercentOfOrder,
            body.AllowCashbackWithCoupon ?? p.AllowCashbackWithCoupon, body.Tiers, CurrentActor(), MergeExtras(body, p));
        return FromResult(await sender.Send(command, cancellationToken), Ok);
    }

    /// <summary>Campos ausentes (inclusive dentro de reviewPoints/automation) mantêm o valor atual.</summary>
    private static LoyaltyProgramExtras MergeExtras(UpdateLoyaltyProgramRequest body, LoyaltyProgramResponse p)
    {
        var r = body.ReviewPoints;
        var a = body.Automation;
        var pr = p.ReviewPoints;
        var pa = p.Automation;
        return new LoyaltyProgramExtras(
            body.RequireOptIn ?? p.RequireOptIn,
            body.PointsPerBrl ?? p.PointsPerBrl,
            body.PointCentsValue ?? p.PointCentsValue,
            body.PointsMinRedemption ?? p.PointsMinRedemption,
            body.PointsExpiryDays ?? p.PointsExpiryDays,
            new ReviewPointsTable(
                r?.RatingOnly ?? pr.RatingOnly, r?.WithText ?? pr.WithText, r?.WithLongText ?? pr.WithLongText, r?.WithPhoto ?? pr.WithPhoto,
                r?.WithPhotoAndLongText ?? pr.WithPhotoAndLongText, r?.LongTextMinLength ?? pr.LongTextMinLength),
            body.ReferralPoints ?? p.ReferralPoints,
            body.ReferralInviteePercent ?? p.ReferralInviteePercent,
            body.CashbackByCategory is { } categories ? [.. categories.Select(c => new CategoryCashback(c.CategoryId ?? string.Empty, c.Percent ?? -1))] : p.CashbackByCategory,
            new CouponAutomation(
                a?.AbandonedCartPercent ?? pa.AbandonedCartPercent, a?.AbandonedCartValidDays ?? pa.AbandonedCartValidDays,
                a?.WinBackPercent ?? pa.WinBackPercent, a?.WinBackAfterDays ?? pa.WinBackAfterDays, a?.WinBackValidDays ?? pa.WinBackValidDays,
                a?.OccasionPercent ?? pa.OccasionPercent, a?.OccasionReminderDays ?? pa.OccasionReminderDays, a?.OccasionValidDays ?? pa.OccasionValidDays));
    }

    [HttpGet("accounts")]
    [Authorize(Roles = Roles.Admins)]
    [RequiresPlanFeature(PlanFeature.Loyalty)]
    public async Task<IActionResult> Accounts([FromQuery] PageParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListLoyaltyAccountsQuery(query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    /// <summary>Passivo em aberto: o lojista precisa ver a dívida antes de aumentar o percentual.</summary>
    [HttpGet("liability")]
    [Authorize(Roles = Roles.Admins)]
    [RequiresPlanFeature(PlanFeature.Loyalty)]
    public async Task<IActionResult> Liability(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetLoyaltyLiabilityQuery(), cancellationToken), Ok);

    [HttpPost("accounts/{id:guid}/adjust")]
    [Authorize(Roles = Roles.Admins)]
    [RequiresPlanFeature(PlanFeature.Loyalty)]
    public async Task<IActionResult> Adjust(Guid id, AdjustLoyaltyRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new AdjustLoyaltyCommand(id, body.Kind, body.Amount ?? 0, body.Reason, body.IdempotencyKey, CurrentActor()), cancellationToken), Ok);
    }

    // ── Área do cliente: exige login (saldo por e-mail seria enumeração e gasto do saldo alheio) ──

    [HttpGet("me")]
    [Authorize(Roles = Roles.Customer)]
    public async Task<IActionResult> Me(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetMyWalletQuery(User.FindFirstValue("email") ?? string.Empty), cancellationToken), Ok);

    [HttpGet("me/statement")]
    [Authorize(Roles = Roles.Customer)]
    public async Task<IActionResult> Statement([FromQuery] PageParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new GetMyStatementQuery(User.FindFirstValue("email") ?? string.Empty, query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    /// <summary>Adere ao programa de fidelidade.</summary>
    [HttpPost("me/opt-in")]
    [Authorize(Roles = Roles.Customer)]
    [ProducesResponseType<LoyaltyAccountEnvelope>(StatusCodes.Status201Created)]
    public async Task<IActionResult> OptIn(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new OptInLoyaltyCommand(User.FindFirstValue("email") ?? string.Empty), cancellationToken), CreatedAccount);

    /// <summary>Sai do programa e zera o saldo acumulado.</summary>
    [HttpPost("me/opt-out")]
    [Authorize(Roles = Roles.Customer)]
    [ProducesResponseType<LoyaltyAccountEnvelope>(StatusCodes.Status201Created)]
    public async Task<IActionResult> OptOut(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new OptOutLoyaltyCommand(User.FindFirstValue("email") ?? string.Empty), cancellationToken), CreatedAccount);

    private ObjectResult CreatedAccount(LoyaltyAccountEnvelope envelope) => StatusCode(StatusCodes.Status201Created, envelope);
}
