using Floruna.Api.Security;
using Floruna.Application.Identity;
using Floruna.Application.Messaging;
using Floruna.Application.Tenants;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Floruna.Api.Controllers;

public sealed record SignupTenantRequest(string? StoreName, string? Slug, string? AdminName, string? Email, string? Password, string? ReferralCode, string? Personality);

public sealed record RequestDomainRequest(string? Domain);

public sealed record StoreProfileRequest(string? Personality, IReadOnlyList<string>? Occasions, string? Goal, string? Region)
{
    public StoreProfileInput ToInput() => new(Personality, Occasions, Goal, Region);
}

public sealed record UpdateMyTenantRequest(string? Name, bool? OnboardingCompleted, StoreProfileRequest? Profile, IReadOnlyList<string>? SupportedLocales);

public sealed record UpdateTenantRequest(string? Name, string? Status, string? Plan, string? CustomDomain);

public sealed record ResetTenantUserPasswordRequest(string? Password);

[Route(Contracts.ApiVersion.RoutePrefix + "/tenants")]
public sealed class TenantsController(ISender sender) : ApiController
{
    /// <summary>Cadastro de nova loja: cria a loja, o usuário master e inicia o teste de 14 dias do Pro.</summary>
    [HttpPost("signup")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingSetup.AuthPolicy)]
    [ProducesResponseType<SignupResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Signup(SignupTenantRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var result = await sender.Send(
            new SignupTenantCommand(
                body.StoreName ?? string.Empty,
                body.Slug ?? string.Empty,
                body.AdminName ?? string.Empty,
                body.Email ?? string.Empty,
                body.Password ?? string.Empty,
                string.IsNullOrEmpty(body.ReferralCode) ? null : body.ReferralCode,
                string.IsNullOrEmpty(body.Personality) ? null : body.Personality),
            cancellationToken);
        return FromResult(result, response => StatusCode(StatusCodes.Status201Created, response));
    }

    /// <summary>Dados, plano, limites e consumo da loja atual.</summary>
    [HttpGet("me")]
    [Authorize(Roles = Roles.Admins + "," + Roles.Cashier)]
    [ProducesResponseType<CurrentTenantResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Me(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCurrentTenantQuery(), cancellationToken), Ok);

    /// <summary>Estado e instruções de DNS do domínio próprio (<c>{ domain: null }</c> se não houver).</summary>
    [HttpGet("me/domain")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    public async Task<IActionResult> DomainStatus(CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetDomainStatusQuery(), cancellationToken);
        return FromResult(result, status => status.Instructions is null ? Ok(new { domain = (string?)null }) : Ok(status.Instructions));
    }

    /// <summary>Reivindica um domínio próprio e devolve o TXT/CNAME a configurar.</summary>
    [HttpPost("me/domain")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [RequiresPlanFeature(PlanFeature.CustomDomain)]
    [ProducesResponseType<DomainInstructions>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RequestDomain(RequestDomainRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new RequestCustomDomainCommand(body.Domain ?? string.Empty, CurrentActor()), cancellationToken), Ok);
    }

    /// <summary>Consulta o DNS e ativa o domínio se o TXT conferir.</summary>
    [HttpPost("me/domain/verify")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [RequiresPlanFeature(PlanFeature.CustomDomain)]
    [EnableRateLimiting(RateLimitingSetup.AuthPolicy)]
    [ProducesResponseType<DomainInstructions>(StatusCodes.Status200OK)]
    public async Task<IActionResult> VerifyDomain(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new VerifyCustomDomainCommand(CurrentActor()), cancellationToken), Ok);

    [HttpDelete("me/domain")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    public async Task<IActionResult> RemoveDomain(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new RemoveCustomDomainCommand(CurrentActor()), cancellationToken));

    // ── Vitrine e plataforma (públicos) ──

    /// <summary>Dados públicos da loja do host: a vitrine decide entre renderizar a loja ou a tela "em preparação".</summary>
    [HttpGet("current")]
    [AllowAnonymous]
    [ProducesResponseType<PublicTenantResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Current(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPublicTenantQuery(), cancellationToken), Ok);

    /// <summary>Contadores públicos reais da plataforma (landing de vendas).</summary>
    [HttpGet("public-stats")]
    [AllowAnonymous]
    [ProducesResponseType<PublicStatsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> PublicStats(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPublicStatsQuery(), cancellationToken), Ok);

    /// <summary>Consultado pelo Caddy antes de emitir certificado sob demanda: 200 para hosts da plataforma, 404 para o resto.</summary>
    [HttpGet("tls-allowed")]
    [AllowAnonymous]
    [ProducesResponseType<TlsAllowedResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TlsAllowed([FromQuery] string? domain, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new TlsAllowedQuery(domain), cancellationToken), Ok);

    // ── Loja atual (painel) ──

    /// <summary>Atualiza nome, onboarding, perfil e idiomas da própria loja.</summary>
    [HttpPatch("me")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [ProducesResponseType<TenantResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateMe(UpdateMyTenantRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateMyTenantCommand(body.Name, body.OnboardingCompleted, body.Profile?.ToInput(), body.SupportedLocales), cancellationToken), Ok);
    }

    /// <summary>Gera título, subtítulo e tagline do banner por IA a partir do perfil (onboarding).</summary>
    [HttpPost("me/onboarding/copy")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [EnableRateLimiting(RateLimitingSetup.AuthPolicy)]
    [ProducesResponseType<StoreCopy>(StatusCodes.Status200OK)]
    public async Task<IActionResult> OnboardingCopy(StoreProfileRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new GenerateOnboardingCopyCommand(body.ToInput()), cancellationToken), Ok);
    }

    /// <summary>Checklist de pré-voo e estado de publicação da loja.</summary>
    [HttpGet("me/go-live")]
    [Authorize(Roles = Roles.Admins)]
    [ProducesResponseType<GoLiveStatus>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GoLive(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetGoLiveStatusQuery(), cancellationToken), Ok);

    /// <summary>Publica a vitrine após o pré-voo (403 se faltar item obrigatório).</summary>
    [HttpPost("me/go-live")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [ProducesResponseType<GoLiveStatus>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Publish(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new PublishStoreCommand(CurrentActor()), cancellationToken), Ok);

    /// <summary>Despublica a loja (volta a rascunho).</summary>
    [HttpDelete("me/go-live")]
    [Authorize(Roles = Roles.Master + "," + Roles.SuperAdmin)]
    [ProducesResponseType<GoLiveStatus>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Unpublish(CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new UnpublishStoreCommand(CurrentActor()), cancellationToken), Ok);

    // ── Plataforma (superadmin) ──

    /// <summary>Lojas paginadas com contagens e resumo da plataforma.</summary>
    [HttpGet]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<TenantListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] int? page, [FromQuery] int? limit, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListTenantsQuery(page, limit), cancellationToken), Ok);

    /// <summary>Domínios próprios verificados (sincronizador de TLS).</summary>
    [HttpGet("custom-domains")]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<CustomDomainListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CustomDomains([FromQuery] int? page, [FromQuery] int? limit, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListCustomDomainsQuery(page, limit), cancellationToken), Ok);

    /// <summary>Atualiza uma loja (nome, status, plano, domínio).</summary>
    [HttpPatch("{id:guid}")]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<TenantResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(Guid id, UpdateTenantRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateTenantCommand(id, body.Name, body.Status, body.Plan, body.CustomDomain), cancellationToken), Ok);
    }

    /// <summary>Exclui definitivamente a loja e todos os seus dados (suspensa + <c>?confirm=slug</c>).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<TenantPurgeResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Purge(Guid id, [FromQuery] string? confirm, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new PurgeTenantCommand(id, confirm), cancellationToken), Ok);

    /// <summary>Equipe de uma loja (suporte).</summary>
    [HttpGet("{id:guid}/users")]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<TeamResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Users(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new ListTenantUsersQuery(id), cancellationToken), Ok);

    /// <summary>Redefine a senha de um admin da loja (suporte); encerra as sessões dele.</summary>
    [HttpPatch("{id:guid}/users/{userId:guid}/password")]
    [Authorize(Roles = Roles.SuperAdmin)]
    [ProducesResponseType<OkResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ResetPassword(Guid id, Guid userId, ResetTenantUserPasswordRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new ResetTenantUserPasswordCommand(id, userId, body.Password ?? string.Empty), cancellationToken), Ok);
    }
}
