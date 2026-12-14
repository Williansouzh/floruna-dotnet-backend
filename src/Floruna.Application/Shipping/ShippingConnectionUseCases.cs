using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Domain.Platform;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Shipping;

public sealed record ShippingConnectionView(bool Configured, bool Connected, string Status, string Environment, string? ConnectedAt, string? AccessExpiresAt, string? RefreshExpiresAt);

public sealed record AuthorizeUrlResponse(string AuthorizeUrl);

/// <summary>Resultado do retorno do Melhor Envio: para onde mandar o navegador.</summary>
public sealed record OAuthReturnResponse(string RedirectUrl);

public sealed record GetShippingConnectionQuery : IQuery<ShippingConnectionView>;

public sealed record StartShippingConnectionCommand : ICommand<AuthorizeUrlResponse>;

public sealed record DisconnectShippingCommand : ICommand;

/// <summary>Retorno do OAuth (<c>?code=...&amp;state=...</c>). Anônimo: quem chama é o navegador do lojista, e a loja vem do <c>state</c> assinado.</summary>
public sealed record CompleteShippingConnectionCommand(string? Code, string? State, string? Error) : ICommand<OAuthReturnResponse>;

public static class ShippingSecretContexts
{
    public static string AccessToken(TenantId tenantId) => $"shipping:{tenantId}:accessToken";

    public static string RefreshToken(TenantId tenantId) => $"shipping:{tenantId}:refreshToken";

    public const string OAuthState = "shipping:oauth-state";
}

/// <summary>
/// O <c>state</c> do OAuth: loja + validade, cifrado e autenticado (AES-GCM). Ninguém forja um state de outra loja,
/// e o callback não precisa de sessão nem de cabeçalho de loja.
/// </summary>
internal static class ShippingOAuthState
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public static string Create(ISecretProtector secrets, TenantId tenantId, DateTimeOffset now) =>
        secrets.Protect($"{tenantId}|{now.Add(Lifetime).ToUnixTimeSeconds()}", ShippingSecretContexts.OAuthState);

    public static TenantId? Read(ISecretProtector secrets, string? state, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(state) || secrets.Unprotect(state, ShippingSecretContexts.OAuthState) is not { } plain)
        {
            return null;
        }

        var parts = plain.Split('|');
        return parts.Length == 2 && Guid.TryParse(parts[0], out var id) && long.TryParse(parts[1], out var expires) && expires >= now.ToUnixTimeSeconds()
            ? new TenantId(id)
            : null;
    }
}

internal sealed class ShippingConnectionHandlers(
    IShippingConnectionRepository connections,
    IMelhorEnvioClient client,
    ISecretProtector secrets,
    ITenantContext tenantContext,
    TenantContext mutableTenantContext,
    ITenantRepository tenants,
    IOptions<MelhorEnvioSettings> options,
    IOptions<PlatformSettings> platform,
    IUnitOfWork unitOfWork,
    TimeProvider clock)
    : IQueryHandler<GetShippingConnectionQuery, ShippingConnectionView>,
      ICommandHandler<StartShippingConnectionCommand, AuthorizeUrlResponse>,
      ICommandHandler<DisconnectShippingCommand>,
      ICommandHandler<CompleteShippingConnectionCommand, OAuthReturnResponse>
{
    public async Task<Result<ShippingConnectionView>> Handle(GetShippingConnectionQuery request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var connection = await connections.GetAsync(cancellationToken);
        if (connection is null)
        {
            return new ShippingConnectionView(settings.IsConfigured, false, "not_connected", settings.Environment, null, null, null);
        }

        // Token de outro ambiente não vale: aparece como "precisa autorizar de novo".
        var wrongEnvironment = connection.Environment != settings.Environment;
        var status = wrongEnvironment ? ShippingConnectionStates.NeedsReauth : connection.Status;
        return new ShippingConnectionView(
            settings.IsConfigured, connection.IsUsable && !wrongEnvironment, status, settings.Environment,
            CatalogMapping.Iso(connection.ConnectedAt), connection.IsUsable ? CatalogMapping.Iso(connection.AccessExpiresAt) : null, connection.IsUsable ? CatalogMapping.Iso(connection.RefreshExpiresAt) : null);
    }

    public Task<Result<AuthorizeUrlResponse>> Handle(StartShippingConnectionCommand request, CancellationToken cancellationToken)
    {
        if (!options.Value.IsConfigured)
        {
            return Task.FromResult<Result<AuthorizeUrlResponse>>(ShippingConnectionErrors.NotConfigured);
        }

        var state = ShippingOAuthState.Create(secrets, tenantContext.RequiredTenantId, clock.GetUtcNow());
        return Task.FromResult<Result<AuthorizeUrlResponse>>(new AuthorizeUrlResponse(client.AuthorizeUrl(state)));
    }

    public async Task<Result> Handle(DisconnectShippingCommand request, CancellationToken cancellationToken)
    {
        if (await connections.GetAsync(cancellationToken) is { } connection)
        {
            connections.Remove(connection);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }

    public async Task<Result<OAuthReturnResponse>> Handle(CompleteShippingConnectionCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var platformHome = $"https://{platform.Value.Domain}/";
        if (ShippingOAuthState.Read(secrets, request.State, now) is not { } tenantId
            || await tenants.GetByIdAsync(tenantId, cancellationToken) is not { } tenant)
        {
            // Sem state válido não dá para saber a loja: volta para a página da plataforma, sem gravar nada.
            return new OAuthReturnResponse(platformHome + "?melhorenvio=error");
        }

        var returnTo = ReturnUrl(tenant);
        if (!string.IsNullOrEmpty(request.Error) || string.IsNullOrWhiteSpace(request.Code)
            || !PlanCatalog.For(tenant.EffectivePlan(now)).Allows(PlanFeature.Shipping))
        {
            return new OAuthReturnResponse(returnTo("error"));
        }

        var exchanged = await client.ExchangeCodeAsync(request.Code, cancellationToken);
        if (exchanged.IsFailure)
        {
            return new OAuthReturnResponse(returnTo("error"));
        }

        // A requisição não é de nenhuma loja (callback anônimo): entra no contexto da loja do state para gravar.
        using (mutableTenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(now), tenant.TimeZone)))
        {
            var tokens = exchanged.Value;
            var access = secrets.Protect(tokens.AccessToken, ShippingSecretContexts.AccessToken(tenant.Id));
            var refresh = secrets.Protect(tokens.RefreshToken, ShippingSecretContexts.RefreshToken(tenant.Id));
            if (await connections.GetAsync(cancellationToken) is { } existing)
            {
                existing.ChangeEnvironment(options.Value.Environment, now);
                existing.Rotate(access, refresh, tokens.AccessExpiresAt, tokens.RefreshExpiresAt, now);
            }
            else
            {
                connections.Add(ShippingConnection.Create(tenant.Id, options.Value.Environment, access, refresh, tokens.AccessExpiresAt, tokens.RefreshExpiresAt, now));
            }

            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new OAuthReturnResponse(returnTo("connected"));
    }

    private Func<string, string> ReturnUrl(Tenant tenant)
    {
        var host = tenant.CustomDomain is { } custom && tenant.CustomDomainVerified ? custom : $"{tenant.Slug.Value}.{platform.Value.Domain}";
        var path = options.Value.ReturnPath;
        return status => $"https://{host}{path.Replace("{status}", status, StringComparison.Ordinal)}";
    }
}
