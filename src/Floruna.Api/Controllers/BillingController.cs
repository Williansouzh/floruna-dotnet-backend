using System.Text.Json;
using Floruna.Application.Billing;
using Floruna.Application.Messaging;
using Floruna.Application.Tenants;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record ChangePlanRequest(string? Plan);

/// <summary>O Mercado Pago manda o id como número ou texto.</summary>
public sealed record SubscriptionWebhookData(JsonElement Id);

public sealed record SubscriptionWebhookBody(string? Type, string? Action, SubscriptionWebhookData? Data);

/// <summary>Assinatura do plano da loja no SaaS (cobrada na conta da plataforma).</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/billing")]
public sealed class BillingController(ISender sender) : ApiController
{
    /// <summary>Tabela pública de planos e limites (landing de vendas).</summary>
    [HttpGet("plans")]
    [AllowAnonymous]
    [ProducesResponseType<PlansResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Plans(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPlansQuery(), cancellationToken), Ok);

    /// <summary>Plano atual da loja, limites, teste grátis e carência.</summary>
    [HttpGet("status")]
    [Authorize(Roles = Roles.Admins)]
    [ProducesResponseType<BillingStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetBillingStatusQuery(), cancellationToken), Ok);

    /// <summary>Histórico de cobrança da loja.</summary>
    [HttpGet("history")]
    [Authorize(Roles = Roles.Admins)]
    [ProducesResponseType<BillingHistoryResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> History(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetBillingHistoryQuery(), cancellationToken), Ok);

    /// <summary>Inicia (ou altera) a assinatura de um plano pago. Devolve o checkout ou <c>changed</c>.</summary>
    [HttpPost("upgrade")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [ProducesResponseType<UpgradeResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Upgrade(ChangePlanRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var email = User.FindFirst("email")?.Value ?? string.Empty;
        return FromResult(await sender.Send(new ChangePlanCommand(email, body.Plan ?? string.Empty), cancellationToken), Ok);
    }

    /// <summary>Cancela a assinatura e volta ao plano Grátis.</summary>
    [HttpPost("cancel")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [ProducesResponseType<OkResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Cancel(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new CancelSubscriptionCommand(), cancellationToken), Ok);

    /// <summary>Webhook de assinaturas do gateway. SEMPRE 200 (erro faria o gateway insistir; o conteúdo nem é confiável).</summary>
    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> Webhook([FromBody] SubscriptionWebhookBody? body, CancellationToken cancellationToken)
    {
        var id = body?.Data?.Id.ValueKind switch
        {
            JsonValueKind.Number => body.Data.Id.GetRawText(),
            JsonValueKind.String => body.Data.Id.GetString(),
            _ => null,
        };
        await sender.Send(new ReceiveSubscriptionWebhookCommand(body?.Type, body?.Action, id), cancellationToken);
        return Ok(new { ok = true });
    }
}

/// <summary>Contador de armazenamento de imagens, consumido pelo BFF de upload (reserva e devolução atômicas).</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/storage")]
public sealed class StorageController(ISender sender) : ApiController
{
    public sealed record ReserveRequest(long? Bytes, long? SeedUsedBytes);

    public sealed record ReleaseRequest(long? Bytes);

    /// <summary>Reserva bytes contra a cota do plano. <c>needs-init</c> pede o uso real medido (semente).</summary>
    [HttpPost("reserve")]
    [Authorize(Roles = Roles.Master + "," + Roles.Manager + "," + Roles.SuperAdmin)]
    [ProducesResponseType<StorageReserveResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Reserve(ReserveRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ReserveStorageCommand(body.Bytes ?? 0, body.SeedUsedBytes), cancellationToken), Ok);
    }

    /// <summary>Devolve bytes reservados quando o upload falha depois da reserva.</summary>
    [HttpPost("release")]
    [Authorize(Roles = Roles.Master + "," + Roles.Manager + "," + Roles.SuperAdmin)]
    [ProducesResponseType<StorageReleaseResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Release(ReleaseRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ReleaseStorageCommand(body.Bytes ?? 0), cancellationToken), Ok);
    }
}
