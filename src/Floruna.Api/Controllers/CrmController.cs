using Floruna.Api.Security;
using Floruna.Application.Crm;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record CreateReminderRequest(
    string? CustomerEmail, string? CustomerName, string? CustomerPhone, string? Occasion, string? NextDate, bool? Yearly, string? Notes);

/// <summary>Carteira de clientes (quem compra e quanto) e lembretes de datas especiais.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/crm")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Crm)]
public sealed class CrmController(ISender sender) : ApiController
{
    /// <summary>Contatos por valor gasto (pedidos pagos, até 200) e lembretes ativos (até 100).</summary>
    [HttpGet]
    public async Task<IActionResult> Dashboard(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCrmDashboardQuery(), cancellationToken), Ok);

    [HttpPost("reminders")]
    public async Task<IActionResult> Create(CreateReminderRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateReminderCommand(
            body.CustomerEmail, body.CustomerName, body.CustomerPhone, body.Occasion, body.NextDate, body.Yearly, body.Notes), cancellationToken),
            r => StatusCode(StatusCodes.Status201Created, r));
    }

    /// <summary>Contato feito: anual vai para o ano seguinte; avulso sai da lista.</summary>
    [HttpPost("reminders/{id:guid}/complete")]
    public async Task<IActionResult> Complete(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new CompleteReminderCommand(id), cancellationToken), r => StatusCode(StatusCodes.Status201Created, r));
}
