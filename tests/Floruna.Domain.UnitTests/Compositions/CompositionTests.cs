using Floruna.Domain.Compositions;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Compositions;

public sealed class CompositionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TenantId Tenant = TenantId.New();

    private static RecipeLine Line(decimal quantity = 12) => new(Guid.NewGuid(), quantity, "stem", 5, true, null);

    private static (CompositionTemplate Template, CompositionVersion Draft) New(params RecipeLine[] lines) =>
        CompositionTemplate.Create(Tenant, Guid.NewGuid(), "var_111111111111111111111111", lines.Length == 0 ? [Line()] : lines, Now);

    [Fact]
    public void A_new_composition_starts_active_at_revision_one_with_a_draft()
    {
        var (template, draft) = New();

        template.Status.ShouldBe(CompositionStatuses.Active);
        template.Revision.ShouldBe(1);
        template.DraftVersionId.ShouldBe(draft.Id);
        template.PublishedVersionId.ShouldBeNull();
        draft.Version.ShouldBe(1);
        draft.State.ShouldBe(CompositionVersionStates.Draft);
        template.DomainEvents.OfType<CompositionCreated>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Claiming_the_revision_only_works_for_the_current_one()
    {
        var (template, _) = New();

        template.ClaimRevision(2, Now).Error.ShouldBe(CompositionErrors.RevisionConflict);
        template.ClaimRevision(1, Now).IsSuccess.ShouldBeTrue();
        template.Revision.ShouldBe(2);
        template.ClaimRevision(1, Now).IsFailure.ShouldBeTrue(); // quem leu a revisão antiga perdeu a corrida
    }

    [Fact]
    public void An_archived_composition_cannot_be_claimed()
    {
        var (template, _) = New();
        template.Archive(Now);

        template.ClaimRevision(1, Now).Error.ShouldBe(CompositionErrors.RevisionConflict);
        template.DomainEvents.OfType<CompositionArchived>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Publishing_freezes_the_version_and_opens_the_next_draft_with_the_same_lines()
    {
        var line = Line(7);
        var (template, draft) = New(line);

        draft.Publish(Now).IsSuccess.ShouldBeTrue();
        var next = template.AdvanceAfterPublish(draft, Now);

        draft.State.ShouldBe(CompositionVersionStates.Published);
        draft.PublishedAt.ShouldBe(Now);
        template.PublishedVersionId.ShouldBe(draft.Id);
        template.DraftVersionId.ShouldBe(next.Id);
        next.Version.ShouldBe(2);
        next.State.ShouldBe(CompositionVersionStates.Draft);
        next.Lines.ShouldBe([line]);
    }

    [Fact]
    public void A_published_version_is_immutable_and_cannot_be_published_twice()
    {
        var (_, draft) = New();
        draft.Publish(Now);

        draft.ReplaceLines([Line()], Now).Error.ShouldBe(CompositionErrors.PublishedIsImmutable);
        draft.Publish(Now).Error.ShouldBe(CompositionErrors.AlreadyPublished);
    }

    [Fact]
    public void Replacing_the_draft_lines_keeps_the_draft_state()
    {
        var (_, draft) = New();
        var replacement = Line(3);

        draft.ReplaceLines([replacement], Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        draft.Lines.ShouldBe([replacement]);
        draft.State.ShouldBe(CompositionVersionStates.Draft);
    }
}
