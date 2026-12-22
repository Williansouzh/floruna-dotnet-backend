using Floruna.Domain.Fiscal;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Fiscal;

public sealed class FiscalProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static FiscalProfileInput Input(bool draft = true, string environment = FiscalEnvironments.Homologacao) =>
        new(true, draft, environment, "12345678000199", "Flores Reais LTDA", "123456789", "simples", "1", null, FiscalDocTypes.Nfce, false,
            "Rua das Flores", "100", null, "Centro", "São Paulo", "SP", "01001000");

    [Fact]
    public void A_new_profile_lists_everything_that_is_missing()
    {
        var profile = FiscalProfile.CreateEmpty(TenantId.New(), Now);
        profile.DraftMode.ShouldBeTrue();
        profile.Readiness().Count.ShouldBe(14);
        profile.Readiness()[0].ShouldBe("CNPJ ausente");
    }

    [Fact]
    public void Secrets_are_kept_when_the_incoming_value_is_null_and_replaced_otherwise()
    {
        var profile = FiscalProfile.CreateEmpty(TenantId.New(), Now);
        profile.Apply(Input(), new FiscalSecrets("cert1", "senha1", "csc1"), Now).IsSuccess.ShouldBeTrue();
        profile.Readiness().ShouldBeEmpty();
        profile.HasCertificate.ShouldBeTrue();

        profile.Apply(Input(), new FiscalSecrets(null, "senha2", null), Now).IsSuccess.ShouldBeTrue();
        profile.CertificateA1.ShouldBe("cert1");
        profile.CertificatePassword.ShouldBe("senha2");
        profile.Csc.ShouldBe("csc1");
    }

    [Fact]
    public void Production_requires_leaving_draft_mode()
    {
        var profile = FiscalProfile.CreateEmpty(TenantId.New(), Now);
        var result = profile.Apply(Input(draft: true, environment: FiscalEnvironments.Producao), new FiscalSecrets(null, null, null), Now);
        result.IsFailure.ShouldBeTrue();
        result.Error.Message.ShouldBe("Desative o modo rascunho antes de selecionar produção.");
        profile.Apply(Input(draft: false, environment: FiscalEnvironments.Producao), new FiscalSecrets(null, null, null), Now).IsSuccess.ShouldBeTrue();
        profile.IsOperational.ShouldBeTrue();
    }

    [Fact]
    public void Cancelling_needs_an_authorized_document_inside_the_thirty_minute_window()
    {
        var document = FiscalDocument.CreateFor(TenantId.New(), Guid.NewGuid(), Now);
        document.CanCancel(Now).IsFailure.ShouldBeTrue();

        document.Request(FiscalDocTypes.Nfce, string.Empty, Now).ShouldBeTrue();
        document.Request(FiscalDocTypes.Nfce, string.Empty, Now).ShouldBeFalse();
        document.CanCancel(Now).IsFailure.ShouldBeTrue();

        document.Authorize("prov-1", "chave", "1", "1", "proto", "https://d", "https://x", Now);
        document.CanCancel(Now.AddMinutes(30)).IsSuccess.ShouldBeTrue();
        var late = document.CanCancel(Now.AddMinutes(31));
        late.Error.Message.ShouldBe("A janela de 30 minutos para cancelamento expirou. Consulte o contador.");

        document.Request(FiscalDocTypes.Nfce, string.Empty, Now).ShouldBeFalse();
        document.MarkCancelled(Now);
        document.Status.ShouldBe(FiscalStatuses.Cancelada);
        document.MarkRejected(Now);
        document.Request(FiscalDocTypes.Nfce, string.Empty, Now).ShouldBeTrue();
    }

    [Fact]
    public void An_nfe_can_be_cancelled_for_twenty_four_hours()
    {
        var document = FiscalDocument.CreateFor(TenantId.New(), Guid.NewGuid(), Now);
        document.Request(FiscalDocTypes.Nfe, string.Empty, Now);
        document.Authorize("prov-1", "chave", "1", "1", "proto", "https://d", "https://x", Now);

        document.CanCancel(Now.AddHours(24)).IsSuccess.ShouldBeTrue();
        document.CanCancel(Now.AddHours(24).AddMinutes(1)).Error.Message.ShouldBe("A janela de 24 horas para cancelamento expirou. Consulte o contador.");
    }
}
