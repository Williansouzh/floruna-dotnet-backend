using Floruna.Application.Audit;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

/// <summary>Trilha de auditoria da loja.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/audit")]
public sealed class AuditController(ISender sender) : ApiController
{
    /// <summary>
    /// Histórico de ações administrativas da loja. Só o dono (e o suporte da plataforma): o histórico expõe o que
    /// cada membro da equipe fez, e um gerente não deve auditar os colegas.
    /// </summary>
    [HttpGet]
    [Authorize(Roles = Roles.SuperAdmin + "," + Roles.Master)]
    public async Task<IActionResult> List([FromQuery] string? page, [FromQuery] string? limit, [FromQuery] string? action, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListAuditQuery(Number(page), Number(limit), action), cancellationToken), Ok);

    /// <summary>Como <c>Number(x) || padrão</c> no Nest: valor malformado não é erro, vira o padrão.</summary>
    private static int Number(string? value) => int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
}
