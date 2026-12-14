using Floruna.Api.Security;
using Floruna.Application.Messaging;
using Floruna.Application.Shipping;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record SaveShippingSettingsRequest(
    bool? Enabled, string? OriginZip, string? SenderName, string? SenderEmail, string? SenderPhone, string? SenderDocument,
    string? Street, string? Number, string? Complement, string? Neighborhood, string? City, string? State,
    int? ExtraProductionDays, ShippingPackageView? DefaultPackage, IReadOnlyList<string>? EnabledServices,
    string? FallbackMode, string? FallbackMessage, string? LocalZonePriority, bool? NonCommercial = null);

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

    /// <summary>Estado da conexão com a conta do Melhor Envio (nunca devolve token).</summary>
    [HttpGet("connection")]
    public async Task<IActionResult> GetConnection(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetShippingConnectionQuery(), cancellationToken), Ok);

    /// <summary>Gera o endereço de autorização do Melhor Envio; o painel manda o lojista para lá.</summary>
    [HttpPost("connection/start")]
    public async Task<IActionResult> StartConnection(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new StartShippingConnectionCommand(), cancellationToken), Ok);

    /// <summary>Desconecta (apaga os tokens guardados). A loja pode conectar de novo quando quiser.</summary>
    [HttpDelete("connection")]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new DisconnectShippingCommand(), cancellationToken));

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
                    body.LocalZonePriority, body.NonCommercial),
                cancellationToken),
            Ok);
    }
}

public sealed record QuoteShippingRequest(string? ZipCode, IReadOnlyList<ShippingQuoteItem>? Items);

/// <summary>Rotas públicas do frete: a cotação do checkout e o retorno do OAuth do Melhor Envio.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/shipping")]
public sealed class ShippingPublicController(ISender sender) : ApiController
{
    /// <summary>
    /// Cota o frete nacional do carrinho. Sempre responde 200 quando a loja não oferece frete nacional
    /// (<c>available=false</c>) ou quando o Melhor Envio falha (<c>fallback</c>): o checkout nunca quebra por causa do frete.
    /// </summary>
    [HttpPost("quote")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.CheckoutPolicy)]
    public async Task<IActionResult> Quote(QuoteShippingRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new QuoteShippingCommand(body.ZipCode, body.Items), cancellationToken), Ok);
    }

    /// <summary>
    /// Retorno do OAuth: o Melhor Envio manda o navegador do lojista para cá com <c>code</c> e <c>state</c>.
    /// Sempre responde com redirecionamento de volta ao painel da loja (<c>?melhorenvio=connected|error</c>).
    /// </summary>
    [HttpGet("oauth/callback")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.AuthPolicy)]
    public async Task<IActionResult> OAuthCallback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new CompleteShippingConnectionCommand(code, state, error), cancellationToken);
        return result.IsSuccess ? Redirect(result.Value.RedirectUrl) : FromResult(result, Ok);
    }
}

public sealed record GenerateShippingLabelRequest(string? InvoiceKey);

/// <summary>Etiqueta do frete nacional de um pedido: gerar, consultar, atualizar o rastreio e cancelar. Plano Profissional em diante.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/orders/{id:guid}/shipping-label")]
[Authorize(Roles = Roles.Admins)]
[RequiresPlanFeature(PlanFeature.Shipping)]
public sealed class ShippingLabelsController(ISender sender) : ApiController
{
    /// <summary>Gera a etiqueta (carrinho, pagamento com o saldo do Melhor Envio, geração). Repetir retoma do passo que parou e nunca paga duas vezes.</summary>
    [HttpPost]
    public async Task<IActionResult> Generate(Guid id, GenerateShippingLabelRequest? body, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GenerateShippingLabelCommand(id, body?.InvoiceKey, CurrentActor()), cancellationToken), Ok);

    [HttpGet]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetShippingLabelQuery(id), cancellationToken), Ok);

    /// <summary>Consulta o rastreio no Melhor Envio e atualiza o pedido.</summary>
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RefreshShippingLabelCommand(id), cancellationToken), Ok);

    /// <summary>Cancela a etiqueta (reembolso do saldo se o Melhor Envio aprovar). Recusado depois da coleta.</summary>
    [HttpDelete]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new CancelShippingLabelCommand(id, CurrentActor()), cancellationToken), Ok);
}
