using Floruna.Application.Abstractions;
using Floruna.Application.I18n;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Tenants;

/// <summary>Cadastro self-service de loja (<c>POST /tenants/signup</c>). RF-PLT-01.</summary>
/// <param name="ReferralCode">Código de indicação de outra loja (opcional; código desconhecido é ignorado, como no Nest).</param>
/// <param name="Personality">Personalidade escolhida no cadastro (opcional): já entra no perfil do onboarding.</param>
public sealed record SignupTenantCommand(
    string StoreName, string Slug, string AdminName, string Email, string Password, string? ReferralCode = null, string? Personality = null)
    : ICommand<SignupResponse>;

internal sealed class SignupTenantValidator : AbstractValidator<SignupTenantCommand>
{
    public SignupTenantValidator()
    {
        RuleFor(x => x.StoreName).NotEmpty().MinimumLength(2).MaximumLength(80)
            .WithMessage("O nome da loja deve ter entre 2 e 80 caracteres.");
        RuleFor(x => x.Slug).NotEmpty().WithMessage("Informe o endereço da loja.");
        RuleFor(x => x.AdminName).NotEmpty().MinimumLength(2).MaximumLength(80)
            .WithMessage("O nome deve ter entre 2 e 80 caracteres.");
        RuleFor(x => x.Email).NotEmpty().EmailAddress().WithMessage("E-mail inválido.");
        RuleFor(x => x.Password).MinimumLength(12).WithMessage("A senha deve ter no mínimo 12 caracteres.");
        RuleFor(x => x.Password).MaximumLength(72).WithMessage("A senha deve ter no máximo 72 caracteres.");
        RuleFor(x => x.ReferralCode).Matches("^[A-Za-z0-9-]{4,24}$").When(x => x.ReferralCode is not null)
            .WithMessage("referralCode inválido.");
        RuleFor(x => x.Personality).Must(p => p is null || StoreProfileOptions.Personalities.Contains(p))
            .WithMessage("personality inválida.");
    }
}

/// <summary>
/// Cria a loja E o usuário master numa ÚNICA transação (um SaveChanges).
/// </summary>
/// <remarks>
/// <para>Exceção consciente à regra "uma transação, um agregado": uma loja sem
/// dono é um estado inválido que ninguém consegue consertar pelo produto.
/// O Nest fazia em dois passos e apagava a loja se o usuário falhasse
/// (compensação manual); aqui o banco garante o tudo-ou-nada.</para>
/// <para>Depende da classe concreta <see cref="TenantContext"/> (e não só da
/// interface) porque precisa ENTRAR no contexto da loja recém-criada.</para>
/// </remarks>
internal sealed class SignupTenantHandler(
    TenantContext tenantContext,
    ITenantRepository tenants,
    IStaffUserRepository users,
    IPasswordHasher passwordHasher,
    IUnitOfWork unitOfWork,
    ITenantResolver tenantResolver,
    ISingleUseTokenRepository singleUseTokens,
    ICredentialHasher credentialHasher,
    IEmailSender mailer,
    IMailTextFactory mailText,
    IOptions<PlatformSettings> platform,
    TimeProvider clock) : ICommandHandler<SignupTenantCommand, SignupResponse>
{
    public async Task<Result<SignupResponse>> Handle(SignupTenantCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();

        var created = Tenant.Create(request.StoreName, request.Slug, now);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var email = Email.Create(request.Email);
        if (email.IsFailure)
        {
            return email.Error;
        }

        var tenant = created.Value;
        tenant.StartTrial(now);
        if (request.ReferralCode is { } referral && await tenants.FindIdByReferralCodeAsync(referral.ToUpperInvariant(), cancellationToken) is { } referrer)
        {
            tenant.ReferredBy(referrer);
        }

        if (request.Personality is not null)
        {
            tenant.UpdateProfile(StoreProfile.Empty with { Personality = request.Personality });
        }

        var master = StaffUser.Create(tenant.Id, request.AdminName, email.Value, passwordHasher.Hash(request.Password), Roles.Master, now);
        if (master.IsFailure)
        {
            return master.Error;
        }

        // Login automático pós-cadastro: o cookie é por host, então o cadastro em floruna.com.br não loga em <loja>.floruna.com.br
        // sem um grant. Mesmo grant e mesma troca do QR do app (2 min, uso único, só o hash fica salvo). Nasce na resposta de quem
        // acabou de definir a senha: não dá poder novo. Vai na MESMA transação: loja, dono e grant existem juntos ou nenhum.
        var loginCode = SecureRandom.HexToken();
        tenants.Add(tenant);
        using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, tenant.EffectivePlan(now))))
        {
            users.Add(master.Value);
            singleUseTokens.Add(SingleUseToken.Issue(
                tenant.Id, SingleUseTokenPurpose.AppPairing, master.Value.Id, credentialHasher.HashOpaque(loginCode), now,
                master.Value.Id.Value, master.Value.SessionVersion));
            try
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (UniqueConstraintViolationException)
            {
                // Índice único no slug: dois cadastros simultâneos com o mesmo endereço.
                return TenantErrors.SlugTaken;
            }

            // Boas-vindas no idioma da loja nova (catálogo de e-mails, com os overrides do superadmin), como o Nest.
            var setupUrl = $"https://{tenant.Slug.Value}.{platform.Value.Domain}/admin/comecar";
            var t = await mailText.CreateAsync(null, cancellationToken);
            await mailer.SendAsync(
                new EmailMessage(
                    master.Value.Email.Value,
                    t.T("billing.welcome.subject", ("store", tenant.Name)),
                    $"{t.T("billing.greeting", ("name", master.Value.Name))}\n\n{PlainText(t.T("billing.welcome.intro", ("store", tenant.Name)))}\n\n" +
                    $"{t.T("billing.welcome.steps")}\n\n{t.T("billing.welcome.cta")}: {setupUrl}"),
                cancellationToken);
        }

        tenantResolver.Invalidate();

        return new SignupResponse(TenantResponse.From(tenant, now), loginCode);
    }

    /// <summary>O catálogo traz o texto do e-mail HTML do Nest (<c>&lt;b&gt;</c>); o e-mail daqui é texto puro.</summary>
    private static string PlainText(string html) => System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", string.Empty);
}
