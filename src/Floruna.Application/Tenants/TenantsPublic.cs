using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Platform;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Tenants;

/// <param name="Verified">Publicada, com domínio próprio verificado e forma de recebimento configurada.</param>
public sealed record PublicTenantResponse(string Name, string Slug, bool Live, bool Verified, LocalesResponse Locales);

/// <summary><c>GET /tenants/current</c>: dados públicos da loja do host (o storefront decide entre vitrine e "em preparação").</summary>
public sealed record GetPublicTenantQuery : IQuery<PublicTenantResponse>;

internal sealed class GetPublicTenantHandler(ITenantContext context, ITenantRepository tenants, GoLiveEvaluator goLive, TimeProvider clock)
    : IQueryHandler<GetPublicTenantQuery, PublicTenantResponse>
{
    public async Task<Result<PublicTenantResponse>> Handle(GetPublicTenantQuery request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        var status = await goLive.EvaluateAsync(tenant, now, cancellationToken);
        var paymentReady = status.Items.FirstOrDefault(i => i.Key == "payment")?.Done ?? false;
        var live = tenant.IsLive(now);

        // A loja monolíngue devolve um idioma só: é o que diz à vitrine para não mostrar o seletor nem anunciar hreflang.
        // O padrão entra na lista mesmo que o lojista o tenha retirado por engano.
        var supported = new[] { tenant.Locale }.Concat(tenant.SupportedLocales.Where(l => l != tenant.Locale)).ToList();
        return new PublicTenantResponse(tenant.Name, tenant.Slug.Value, live, live && tenant.CustomDomainVerified && paymentReady, new LocalesResponse(tenant.Locale, supported));
    }
}

public sealed record PublicStatsResponse(int LiveStores);

/// <summary><c>GET /tenants/public-stats</c>: contadores reais da plataforma (landing de vendas).</summary>
public sealed record GetPublicStatsQuery : IQuery<PublicStatsResponse>;

internal sealed class GetPublicStatsHandler(IPlatformQueries platform, TimeProvider clock) : IQueryHandler<GetPublicStatsQuery, PublicStatsResponse>
{
    public async Task<Result<PublicStatsResponse>> Handle(GetPublicStatsQuery request, CancellationToken cancellationToken) =>
        new PublicStatsResponse(await platform.CountLiveStoresAsync(clock.GetUtcNow(), cancellationToken));
}

public sealed record TlsAllowedResponse(bool Allowed);

/// <summary>
/// <c>GET /tenants/tls-allowed?domain=</c>: consultado pelo Caddy antes de emitir certificado sob demanda. Só vale
/// a raiz da plataforma e hosts que levam a uma loja (senão qualquer domínio apontado para o IP gastaria o limite do Let's Encrypt).
/// </summary>
public sealed record TlsAllowedQuery(string? Domain) : IQuery<TlsAllowedResponse>;

internal sealed partial class TlsAllowedHandler(ITenantResolver resolver, IOptions<PlatformSettings> platform) : IQueryHandler<TlsAllowedQuery, TlsAllowedResponse>
{
    public static readonly Error NotServed = Error.NotFound("NOT_FOUND", "Host não atendido pela plataforma.");

    public async Task<Result<TlsAllowedResponse>> Handle(TlsAllowedQuery request, CancellationToken cancellationToken)
    {
        var host = (request.Domain ?? string.Empty).ToLowerInvariant().Trim();
        if (host.Length == 0 || host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || IsIpAddress(host))
        {
            return NotServed;
        }

        var normalized = PortSuffix().Replace(host, string.Empty);
        normalized = normalized.StartsWith("www.", StringComparison.Ordinal) ? normalized[4..] : normalized;
        var root = platform.Value.Domain.ToLowerInvariant();
        if (root.Length > 0 && normalized == root)
        {
            return new TlsAllowedResponse(true);
        }

        return await resolver.ResolveByHostAsync(host, cancellationToken) is null ? NotServed : new TlsAllowedResponse(true);
    }

    private static bool IsIpAddress(string host) => Ipv4().IsMatch(host) || host.Contains(':', StringComparison.Ordinal);

    [GeneratedRegex(@":\d+$")]
    private static partial Regex PortSuffix();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial Regex Ipv4();
}

/// <summary><c>PATCH /tenants/me</c>: o dono atualiza nome, onboarding, perfil e idiomas da própria loja.</summary>
public sealed record UpdateMyTenantCommand(string? Name, bool? OnboardingCompleted, StoreProfileInput? Profile, IReadOnlyList<string>? SupportedLocales)
    : ICommand<TenantResponse>;

internal sealed class UpdateMyTenantValidator : AbstractValidator<UpdateMyTenantCommand>
{
    public UpdateMyTenantValidator()
    {
        RuleFor(x => x.Name).MinimumLength(2).MaximumLength(80).When(x => x.Name is not null)
            .WithMessage("O nome da loja deve ter entre 2 e 80 caracteres.");
        RuleFor(x => x.Profile!).SetValidator(new StoreProfileInputValidator()).When(x => x.Profile is not null);
        RuleFor(x => x.SupportedLocales).Must(v => v is null || v.All(StoreLocales.All.Contains)).WithMessage("supportedLocales inválido.");
    }
}

internal sealed class UpdateMyTenantHandler(
    ITenantContext context, ITenantRepository tenants, IUnitOfWork unitOfWork, ITenantResolver resolver, TimeProvider clock)
    : ICommandHandler<UpdateMyTenantCommand, TenantResponse>
{
    public async Task<Result<TenantResponse>> Handle(UpdateMyTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        if (request.Name is not null && tenant.Rename(request.Name) is { IsFailure: true } renamed)
        {
            return renamed.Error;
        }

        if (request.OnboardingCompleted is { } completed)
        {
            tenant.SetOnboardingCompleted(completed);
        }

        if (request.SupportedLocales is { } locales)
        {
            tenant.SetSupportedLocales(locales);
        }

        if (request.Profile is { } p)
        {
            tenant.UpdateProfile(new StoreProfile(p.Personality, p.Occasions ?? [], p.Goal, p.Region ?? string.Empty));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        resolver.Invalidate();
        return TenantResponse.From(tenant, clock.GetUtcNow());
    }
}
