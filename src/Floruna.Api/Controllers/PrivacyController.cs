using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Privacy;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record EraseMyAccountRequest(string? Password);

public sealed record SubjectContactRequest(string? Email, string? Phone);

/// <summary>
/// Direitos do titular (LGPD): acesso/portabilidade e eliminação. <c>me/*</c> é self-service do cliente logado;
/// <c>subjects/*</c> é a via do dono da loja para atender titulares sem conta (checkout convidado).
/// </summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/privacy")]
[EnableRateLimiting(RateLimitingSetup.PrivacyPolicy)]
public sealed class PrivacyController(ISender sender) : ApiController
{
    /// <summary>Exporta todos os dados do cliente autenticado.</summary>
    [HttpGet("me/export")]
    [Authorize(Roles = Roles.Customer)]
    public async Task<IActionResult> ExportMe(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ExportMyDataCommand(CurrentUserId, CurrentActor()), cancellationToken), Ok);

    /// <summary>Exclui a conta do cliente e anonimiza seus pedidos.</summary>
    [HttpPost("me/erase")]
    [Authorize(Roles = Roles.Customer)]
    public async Task<IActionResult> EraseMe(EraseMyAccountRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new EraseMyAccountCommand(CurrentUserId, body.Password, CurrentActor()), cancellationToken), Ok);
    }

    /// <summary>Exporta os dados de um titular por e-mail/telefone (painel).</summary>
    [HttpPost("subjects/export")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    public async Task<IActionResult> ExportSubject(SubjectContactRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ExportSubjectCommand(body.Email, body.Phone, CurrentActor()), cancellationToken), Ok);
    }

    /// <summary>Anonimiza pedidos e remove conta/inscrições de um titular (painel).</summary>
    [HttpPost("subjects/erase")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    public async Task<IActionResult> EraseSubject(SubjectContactRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new EraseSubjectCommand(body.Email, body.Phone, CurrentActor()), cancellationToken), Ok);
    }
}
