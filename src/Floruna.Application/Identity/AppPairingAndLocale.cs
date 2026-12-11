using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Domain.Audit;
using Floruna.Domain.Identity;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Identity;

public sealed record AppPairingResponse(string Code, string ExpiresAt);

/// <summary>
/// QR code de "App móvel" (<c>POST /auth/admin/app-pairing</c>): grant de uso único (2 min) que leva a sessão de quem está no painel
/// para o app. Só na loja em que foi gerado; sessão de suporte (impersonação) não gera.
/// </summary>
/// <param name="TokenTenantId">Loja do token de quem pede (o superadmin navega por várias).</param>
public sealed record CreateAppPairingCommand(Guid TokenTenantId, AuditActor Actor) : ICommand<AppPairingResponse>;

internal sealed class CreateAppPairingHandler(
    ITenantContext tenantContext,
    IStaffUserRepository users,
    ISingleUseTokenRepository singleUseTokens,
    ICredentialHasher credentialHasher,
    IAuditRepository audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : ICommandHandler<CreateAppPairingCommand, AppPairingResponse>
{
    public static readonly Error WrongStore = Error.Forbidden("FORBIDDEN", "Gere o QR code pelo painel da própria loja.");
    public static readonly Error SupportSession = Error.Forbidden("FORBIDDEN", "Sessões de suporte não podem conectar o app.");

    public async Task<Result<AppPairingResponse>> Handle(CreateAppPairingCommand request, CancellationToken cancellationToken)
    {
        if (tenantContext.Tenant is not { } tenant || tenant.Id.Value != request.TokenTenantId)
        {
            return WrongStore;
        }

        if (request.Actor.ImpersonatedBy is not null)
        {
            return SupportSession;
        }

        var user = await users.GetByIdAsync(new StaffUserId(request.Actor.UserId ?? Guid.Empty), cancellationToken);
        if (user is null)
        {
            return IdentityErrors.UserNotFound;
        }

        var now = clock.GetUtcNow();
        var code = SecureRandom.HexToken();
        var grant = SingleUseToken.Issue(tenant.Id, SingleUseTokenPurpose.AppPairing, user.Id, credentialHasher.HashOpaque(code), now, user.Id.Value, user.SessionVersion);
        singleUseTokens.Add(grant);
        audit.Add(AuditEntry.Record(tenant.Id, AuditActions.AppPairing, request.Actor, "user", user.Id.ToString(), "QR code de acesso ao app móvel gerado", now));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new AppPairingResponse(code, grant.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    }
}

/// <summary>Troca o QR pela sessão do painel (<c>POST /auth/admin/app-pairing/exchange</c>, pública, uso único).</summary>
public sealed record ExchangeAppPairingCommand(string? Code) : ICommand<AuthResult>;

internal sealed class ExchangeAppPairingValidator : AbstractValidator<ExchangeAppPairingCommand>
{
    public ExchangeAppPairingValidator() =>
        RuleFor(x => x.Code).NotNull().Length(64).WithMessage("code deve ter 64 caracteres");
}

internal sealed class ExchangeAppPairingHandler(
    ITenantContext tenantContext,
    ISingleUseTokenRepository singleUseTokens,
    ICredentialHasher credentialHasher,
    IStaffUserRepository users,
    IAccessTokenIssuer tokens,
    TimeProvider clock) : ICommandHandler<ExchangeAppPairingCommand, AuthResult>
{
    public static readonly Error Expired = Error.Unauthorized("AUTHENTICATION_REQUIRED", "QR code expirado ou já usado. Gere outro no painel.");

    public async Task<Result<AuthResult>> Handle(ExchangeAppPairingCommand request, CancellationToken cancellationToken)
    {
        if (tenantContext.Tenant is null)
        {
            return Domain.Platform.TenantErrors.NotResolved;
        }

        var grant = await singleUseTokens.TryConsumeAsync(
            SingleUseTokenPurpose.AppPairing, credentialHasher.HashOpaque(request.Code!), clock.GetUtcNow(), cancellationToken);
        var user = grant is null ? null : await users.GetByIdAsync(grant.UserId, cancellationToken);
        if (grant is null || user is null || user.SessionVersion != grant.SessionVersion)
        {
            return Expired;
        }

        return AuthResults.For(user, tokens.IssueFor(user));
    }
}

/// <summary>
/// Idioma do painel (<c>PATCH /auth/admin/locale</c>). O idioma viaja no JWT (o proxy o lê no edge), então a mesma resposta
/// REEMITE a sessão com ele. Não revoga outras sessões.
/// </summary>
public sealed record ChangeMyLocaleCommand(Guid UserId, string? Locale) : ICommand<AuthResult>;

internal sealed class ChangeMyLocaleHandler(IStaffUserRepository users, IAccessTokenIssuer tokens, IUnitOfWork unitOfWork)
    : ICommandHandler<ChangeMyLocaleCommand, AuthResult>
{
    public async Task<Result<AuthResult>> Handle(ChangeMyLocaleCommand request, CancellationToken cancellationToken)
    {
        var user = await users.GetByIdAsync(new StaffUserId(request.UserId), cancellationToken);
        if (user is null)
        {
            return IdentityErrors.UserNotFound;
        }

        var changed = user.ChangeLocale(request.Locale);
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return AuthResults.For(user, tokens.IssueFor(user));
    }
}
