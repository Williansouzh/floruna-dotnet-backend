using Floruna.Application.Abstractions;
using Floruna.Application.Tenants;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Floruna.Application.UnitTests.Tenants;

public sealed class SignupTenantHandlerTests
{
    private readonly TenantContext _tenantContext = new();
    private readonly ITenantRepository _tenants = Substitute.For<ITenantRepository>();
    private readonly IStaffUserRepository _users = Substitute.For<IStaffUserRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ITenantResolver _resolver = Substitute.For<ITenantResolver>();
    private readonly ISingleUseTokenRepository _singleUseTokens = Substitute.For<ISingleUseTokenRepository>();
    private readonly ICredentialHasher _credentialHasher = Substitute.For<ICredentialHasher>();
    private readonly IEmailSender _mailer = Substitute.For<IEmailSender>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));

    public SignupTenantHandlerTests()
    {
        _hasher.Hash(Arg.Any<string>()).Returns("$hash");
        _credentialHasher.HashOpaque(Arg.Any<string>()).Returns("sha256");
    }

    private SignupTenantHandler Handler() => new(
        _tenantContext, _tenants, _users, _hasher, _unitOfWork, _resolver, _singleUseTokens, _credentialHasher, _mailer, MailText(),
        Microsoft.Extensions.Options.Options.Create(new PlatformSettings()), _clock);

    private static Floruna.Application.I18n.MailTextFactory MailText()
    {
        var translations = Substitute.For<Floruna.Application.I18n.ITranslationStore>();
        translations.MessagesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        var catalog = Substitute.For<Floruna.Application.I18n.IApiMessageCatalog>();
        catalog.Baseline(Arg.Any<string>()).Returns(new Dictionary<string, string>
        {
            ["billing.welcome.subject"] = "Bem-vinda, {store}!",
            ["billing.greeting"] = "Olá, {name}",
            ["billing.welcome.intro"] = "<b>{store}</b> já está no ar!",
            ["billing.welcome.steps"] = "Passo a passo.",
            ["billing.welcome.cta"] = "Configurar minha loja",
        });
        return new Floruna.Application.I18n.MailTextFactory(translations, catalog, new TenantContext(), Substitute.For<ITenantRepository>());
    }

    private static SignupTenantCommand Command(string slug = "jardim-secreto") =>
        new("Jardim Secreto", slug, "Maria Silva", "maria@jardim.com.br", "senha-bem-longa-123");

    [Fact]
    public async Task Creates_store_in_trial_and_its_master_user_in_one_save()
    {
        StaffUser? savedUser = null;
        _users.When(u => u.Add(Arg.Any<StaffUser>())).Do(call => savedUser = call.Arg<StaffUser>());

        var result = await Handler().Handle(Command(), default);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Tenant.Slug.ShouldBe("jardim-secreto");
        result.Value.Tenant.Plan.ShouldBe("free");
        result.Value.Tenant.EffectivePlan.ShouldBe("pro");
        result.Value.Tenant.InTrial.ShouldBeTrue();
        result.Value.Tenant.TrialEndsAt.ShouldBe("2026-12-02T12:00:00.000Z");

        savedUser.ShouldNotBeNull().Role.ShouldBe(Roles.Master);
        savedUser.TenantId.ToString().ShouldBe(result.Value.Tenant.Id);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        result.Value.LoginCode.ShouldNotBeNull().Length.ShouldBe(64);
        _singleUseTokens.Received(1).Add(Arg.Is<SingleUseToken>(t => t.Purpose == SingleUseTokenPurpose.AppPairing && t.SecretHash == "sha256"));
        await _mailer.Received(1).SendAsync(
            Arg.Is<EmailMessage>(m => m.To == "maria@jardim.com.br" && m.Subject == "Bem-vinda, Jardim Secreto!"
                && m.TextBody.Contains("Jardim Secreto já está no ar!") && m.TextBody.Contains("https://jardim-secreto.floruna.com.br/admin/comecar")),
            Arg.Any<CancellationToken>());
        _resolver.Received(1).Invalidate();
    }

    [Fact]
    public async Task Leaves_the_tenant_context_after_saving()
    {
        await Handler().Handle(Command(), default);

        _tenantContext.Tenant.ShouldBeNull();
    }

    [Fact]
    public async Task Reserved_slug_is_rejected_before_touching_the_database()
    {
        var result = await Handler().Handle(Command("admin"), default);

        result.Error.ShouldBe(TenantErrors.SlugReserved);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task Unique_violation_on_save_means_slug_taken()
    {
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new UniqueConstraintViolationException("ix_tenants_slug", new InvalidOperationException()));

        var result = await Handler().Handle(Command(), default);

        result.Error.ShouldBe(TenantErrors.SlugTaken);
        _resolver.DidNotReceive().Invalidate();
    }
}
