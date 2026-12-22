using Floruna.Api.Security;
using Floruna.Application.Fiscal;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record SaveFiscalProfileRequest(
    bool? Enabled, bool? DraftMode, string? Environment, string? Cnpj, string? RazaoSocial, string? InscricaoEstadual, string? Regime, string? CertificateA1,
    string? CertificatePassword, string? Csc, string? CscId, string? ProviderRef, string? DocTypeDefault, bool? PdvFiscalDefault, string? Street, string? Number,
    string? Complement, string? Neighborhood, string? City, string? State, string? ZipCode, int? NfceSeries, int? NfceNextNumber, int? NfeSeries, int? NfeNextNumber);

public sealed record CancelFiscalRequest(string? Reason);

/// <summary>Perfil fiscal da loja e operações sobre o documento fiscal de um pedido. Certificado, senha e CSC são guardados cifrados e nunca devolvidos.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/fiscal")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Fiscal)]
public sealed class FiscalController(ISender sender) : ApiController
{
    /// <summary>Perfil fiscal (sem segredos), se o plano permite e o que falta para emitir.</summary>
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFiscalProfileQuery(), cancellationToken), Ok);

    /// <summary>Grava o perfil fiscal. Habilitar com cadastro incompleto é recusado e deixa o perfil desabilitado.</summary>
    [HttpPut("profile")]
    public async Task<IActionResult> SaveProfile(SaveFiscalProfileRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(
            await sender.Send(
                new SaveFiscalProfileCommand(
                    body.Enabled, body.DraftMode, body.Environment, body.Cnpj, body.RazaoSocial, body.InscricaoEstadual, body.Regime, body.CertificateA1, body.CertificatePassword,
                    body.Csc, body.CscId, body.ProviderRef, body.DocTypeDefault, body.PdvFiscalDefault, body.Street, body.Number, body.Complement, body.Neighborhood, body.City,
                    body.State, body.ZipCode, body.NfceSeries, body.NfceNextNumber, body.NfeSeries, body.NfeNextNumber),
                cancellationToken),
            Ok);
    }

    /// <summary>Refaz a emissão do documento fiscal de um pedido pago.</summary>
    [HttpPost("orders/{id}/retry")]
    public async Task<IActionResult> Retry(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RetryFiscalCommand(id), cancellationToken), Ok);

    /// <summary>XML autorizado da última nota do pedido (base64).</summary>
    [HttpGet("orders/{id}/xml")]
    public async Task<IActionResult> Xml(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFiscalXmlQuery(id), cancellationToken), Ok);

    /// <summary>Zip com os XMLs das notas do mês (<c>AAAA-MM</c>) para a contabilidade; as canceladas vão numa pasta própria.</summary>
    [HttpGet("xml")]
    public async Task<IActionResult> ExportXml([FromQuery] string? month, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ExportFiscalXmlQuery(month), cancellationToken), Ok);

    /// <summary>Cancela o documento fiscal autorizado (NFC-e até 30 minutos e NF-e até 24 horas depois da autorização; motivo com ao menos 15 caracteres).</summary>
    [HttpPost("orders/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancelFiscalRequest? body, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new CancelFiscalCommand(id, body?.Reason), cancellationToken), Ok);
}

/// <summary>Impressão da nota: separada porque o operador de caixa também imprime, e o resto do fiscal é só de quem administra.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/fiscal/orders/{id}/danfe")]
[Authorize(Roles = Roles.PointOfSale)]
[RequiresPlanFeature(PlanFeature.Fiscal)]
public sealed class FiscalDanfeController(ISender sender) : ApiController
{
    /// <summary>PDF da nota autorizada do pedido (base64).</summary>
    [HttpGet]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetFiscalDanfeQuery(id), cancellationToken), Ok);
}
