using Floruna.Api.Security;
using Floruna.Application.Commercial;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record SubscribeRequest(string? PlanId, string? CustomerName, string? CustomerEmail, string? CustomerPhone, string? DeliveryAddress);

public sealed record CreateSubscriptionPlanRequest(string? Name, string? Description, long? Price, string? Frequency, IReadOnlyList<string>? ProductIds, bool? Active);

public sealed record ProposalItemRequest(string? Description, int? Quantity, long? UnitPrice, long? FrozenUnitCost);

public sealed record CreateProposalRequest(
    string? Title, string? CustomerName, string? CustomerEmail, string? CustomerPhone, string? EventDate, string? Venue,
    IReadOnlyList<ProposalItemRequest>? Items, long? Discount, string? Notes);

/// <summary>Clube das Flores (assinaturas) e propostas de evento. Aprovar proposta e ativar assinatura geram contas a receber.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/commercial")]
[RequiresPlanFeature(PlanFeature.Commercial)]
public sealed class CommercialController(ISender sender) : ApiController
{
    /// <summary>Planos ativos da loja (vitrine), do mais barato ao mais caro.</summary>
    [HttpGet("subscription-plans")]
    [AllowAnonymous]
    public async Task<IActionResult> PublicPlans(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListPublicPlansQuery(), cancellationToken), Ok);

    /// <summary>Adesão pela vitrine: nasce <c>pending</c>, com o preço do plano congelado.</summary>
    [HttpPost("subscriptions")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.CheckoutPolicy)]
    public async Task<IActionResult> Subscribe(SubscribeRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new SubscribeCommand(body.PlanId, body.CustomerName, body.CustomerEmail, body.CustomerPhone, body.DeliveryAddress), cancellationToken), Status201);
    }

    [HttpGet("admin")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> Overview(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCommercialOverviewQuery(), cancellationToken), Ok);

    [HttpPost("admin/plans")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> CreatePlan(CreateSubscriptionPlanRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateSubscriptionPlanCommand(body.Name, body.Description, body.Price ?? 0, body.Frequency, body.ProductIds, body.Active), cancellationToken), Status201);
    }

    [HttpPost("admin/proposals")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> CreateProposal(CreateProposalRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateProposalCommand(
            body.Title, body.CustomerName, body.CustomerEmail, body.CustomerPhone, body.EventDate, body.Venue,
            body.Items?.Select(i => new ProposalItemInput(i.Description, i.Quantity ?? 0, i.UnitPrice ?? -1, i.FrozenUnitCost ?? -1)).ToList(),
            body.Discount, body.Notes), cancellationToken), Status201);
    }

    /// <summary>Ativa, pausa ou cancela. A primeira ativação começa a recorrência e lança o primeiro recebível.</summary>
    [HttpPatch("admin/subscriptions/{id:guid}/{status}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> SubscriptionStatus(Guid id, string status, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new SetSubscriptionStatusCommand(id, status), cancellationToken), Ok);

    /// <summary>Muda o estado da proposta; aprovada vira conta a receber (vencimento na data do evento).</summary>
    [HttpPatch("admin/proposals/{id:guid}/{status}")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> ProposalStatus(Guid id, string status, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new SetProposalStatusCommand(id, status), cancellationToken), Ok);

    /// <summary>MRR, churn (30 dias) e ciclos médios do Clube das Flores.</summary>
    [HttpGet("admin/club-metrics")]
    [Authorize(Roles = Roles.Admins)]
    public async Task<IActionResult> ClubMetrics(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetClubMetricsQuery(), cancellationToken), Ok);

    private ObjectResult Status201(object value) => StatusCode(StatusCodes.Status201Created, value);
}
