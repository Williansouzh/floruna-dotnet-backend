using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Shipping;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record SaveShippingSettingsRequest(
    bool? Enabled, string? OriginZip, string? SenderName, string? SenderEmail, string? SenderPhone, string? SenderDocument,
    string? Street, string? Number, string? Complement, string? Neighborhood, string? City, string? State,
    int? ExtraProductionDays, ShippingPackageView? DefaultPackage, IReadOnlyList<string>? EnabledServices,
    string? FallbackMode, string? FallbackMessage, string? LocalZonePriority);

/// <summary>Configuração do frete nacional (Melhor Envio): origem, remetente, prazo de produção, embalagem padrão e contingência. Plano Profissional em diante.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/shipping")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Shipping)]
public sealed class ShippingController(ISender sender) : ApiController
{
    /// <summary>Configuração atual (em branco se a loja nunca configurou) e o que falta para ativar.</summary>
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetShippingSettingsQuery(), cancellationToken), Ok);

    /// <summary>Grava o formulário inteiro. Ativar com cadastro incompleto é recusado e deixa o frete desativado.</summary>
    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings(SaveShippingSettingsRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(
            await sender.Send(
                new SaveShippingSettingsCommand(
                    body.Enabled, body.OriginZip, body.SenderName, body.SenderEmail, body.SenderPhone, body.SenderDocument, body.Street, body.Number, body.Complement,
                    body.Neighborhood, body.City, body.State, body.ExtraProductionDays, body.DefaultPackage, body.EnabledServices, body.FallbackMode, body.FallbackMessage,
                    body.LocalZonePriority),
                cancellationToken),
            Ok);
    }
}
