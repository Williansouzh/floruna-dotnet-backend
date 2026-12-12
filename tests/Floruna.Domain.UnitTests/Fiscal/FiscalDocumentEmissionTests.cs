using Floruna.Domain.Fiscal;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Fiscal;

public sealed class FiscalDocumentEmissionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static FiscalDocument New() => FiscalDocument.CreateFor(TenantId.New(), Guid.NewGuid(), Now);

    [Fact]
    public void Requesting_queues_exactly_one_emission_and_a_repeat_while_pending_queues_nothing()
    {
        var document = New();

        document.Request(FiscalDocTypes.Nfe, "11222333000181", Now).ShouldBeTrue();
        document.Request(FiscalDocTypes.Nfe, "11222333000181", Now).ShouldBeFalse();

        var queued = document.DomainEvents.OfType<FiscalEmitRequested>().ShouldHaveSingleItem();
        queued.OrderId.ShouldBe(document.OrderId);
        queued.DocType.ShouldBe(FiscalDocTypes.Nfe);
    }

    [Fact]
    public void A_rejection_keeps_the_reason_cut_at_500_and_still_needs_emission()
    {
        var document = New();
        document.Request(FiscalDocTypes.Nfce, string.Empty, Now);

        document.Reject(new string('x', 700), Now);

        document.Status.ShouldBe(FiscalStatuses.Rejeitada);
        document.LastError.Length.ShouldBe(FiscalDocument.MaxError);
        document.NeedsEmission.ShouldBeTrue();
    }

    [Fact]
    public void Waiting_for_the_provider_stays_pending_with_its_id_and_authorization_ends_the_need()
    {
        var document = New();
        document.Request(FiscalDocTypes.Nfce, string.Empty, Now);

        document.AwaitProvider("prov-9", Now);
        document.Status.ShouldBe(FiscalStatuses.Pendente);
        document.ProviderId.ShouldBe("prov-9");
        document.LastError.ShouldBe("Aguardando autorização do provedor.");
        document.NeedsEmission.ShouldBeTrue();

        document.Authorize("prov-9", "chave", "1", "1", "proto", "https://d", "https://x", Now);
        document.NeedsEmission.ShouldBeFalse();
        document.LastError.ShouldBeEmpty();
    }

    [Fact]
    public void A_document_that_was_never_requested_has_nothing_to_emit() => New().NeedsEmission.ShouldBeFalse();
}
