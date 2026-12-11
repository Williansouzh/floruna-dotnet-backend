using Floruna.Api.Security;
using Floruna.Application.Availability;
using Floruna.Application.Messaging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record QuoteAvailabilityRequest(string? VariantId, int? Quantity, string? TargetDate);

/// <summary>Cotação de disponibilidade material. Pública porque a vitrine precisa dela antes do checkout; não reserva estoque.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/availability")]
public sealed class AvailabilityController(ISender sender) : ApiController
{
    /// <summary>Verifica se a variação pode ser produzida para a data (receita publicada, perda esperada, saldo livre e validade dos lotes).</summary>
    [HttpPost("quote")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.CheckoutPolicy)]
    public async Task<IActionResult> Quote(QuoteAvailabilityRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new QuoteAvailabilityCommand(body.VariantId, body.Quantity, body.TargetDate), cancellationToken), Ok);
    }
}
