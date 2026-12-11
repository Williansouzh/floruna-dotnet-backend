using Floruna.Application.I18n;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record UpsertTranslationRequest(string? Locale, string? Key, string? Value, string? BaselineHash);

/// <summary>Traduções da PLATAFORMA (sem escopo de loja, por desenho). A leitura de overrides é pública; o resto é do superadmin.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/i18n")]
public sealed class I18nController(ISender sender) : ApiController
{
    /// <summary>Traduções publicadas para um idioma. Público: é o texto da interface, que o front precisa antes de haver sessão.</summary>
    [HttpGet("overrides")]
    [AllowAnonymous]
    public async Task<IActionResult> Overrides([FromQuery] string? locale, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetTranslationOverridesQuery(locale), cancellationToken), Ok);

    /// <summary>Catálogo em arquivo da API (e-mails), para o painel.</summary>
    [HttpGet("api-baseline")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> ApiBaseline([FromQuery] string? locale, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetApiBaselineQuery(locale), cancellationToken), Ok);

    /// <summary>Overrides com metadados, para o painel.</summary>
    [HttpGet("overrides/managed")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Managed([FromQuery] string? locale, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListManagedOverridesQuery(locale), cancellationToken), Ok);

    /// <summary>Publica uma tradução.</summary>
    [HttpPut("overrides")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Upsert(UpsertTranslationRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpsertTranslationCommand(body.Locale, body.Key, body.Value, body.BaselineHash, CurrentUserId), cancellationToken));
    }

    /// <summary>Remove a tradução; o baseline volta a valer.</summary>
    [HttpDelete("overrides/{locale}/{key}")]
    [Authorize(Roles = Roles.SuperAdmin)]
    public async Task<IActionResult> Remove(string locale, string key, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RemoveTranslationCommand(locale, key), cancellationToken));
}
