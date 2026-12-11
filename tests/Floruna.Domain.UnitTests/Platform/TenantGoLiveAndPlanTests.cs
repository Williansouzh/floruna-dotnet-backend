using Floruna.Domain.Platform;

namespace Floruna.Domain.UnitTests.Platform;

public sealed class TenantGoLiveAndPlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static Tenant NewTenant() => Tenant.Create("Flora & Lis", "flora-lis", Now).Value;

    [Fact]
    public void New_store_is_a_draft_with_the_default_locale()
    {
        var tenant = NewTenant();

        tenant.GoLiveAt.ShouldBeNull();
        tenant.IsLive(Now).ShouldBeFalse();
        tenant.OnboardingCompleted.ShouldBeFalse();
        tenant.SupportedLocales.ShouldBe(["pt-BR"]);
        tenant.Profile.ShouldBe(StoreProfile.Empty);
    }

    [Fact]
    public void Publish_is_idempotent_and_keeps_the_first_date()
    {
        var tenant = NewTenant();

        tenant.Publish(Now);
        tenant.Publish(Now.AddDays(2));

        tenant.GoLiveAt.ShouldBe(Now);
        tenant.IsLive(Now).ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_store_is_not_live_even_when_published()
    {
        var tenant = NewTenant();
        tenant.Publish(Now);

        tenant.Suspend();

        tenant.IsLive(Now).ShouldBeFalse();
    }

    [Fact]
    public void Unpublish_returns_the_store_to_draft()
    {
        var tenant = NewTenant();
        tenant.Publish(Now);

        tenant.Unpublish();

        tenant.GoLiveAt.ShouldBeNull();
        tenant.IsLive(Now).ShouldBeFalse();
    }

    [Fact]
    public void Supported_locales_always_include_the_default_and_drop_duplicates()
    {
        var tenant = NewTenant();

        tenant.SetSupportedLocales(["en-US", "en-US", "es-419"]);

        tenant.SupportedLocales.ShouldBe(["pt-BR", "en-US", "es-419"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("X")]
    public void Rename_validates_the_length(string name)
    {
        var tenant = NewTenant();

        tenant.Rename(name).Error.ShouldBe(TenantErrors.NameInvalid);
        tenant.Name.ShouldBe("Flora & Lis");
    }

    [Fact]
    public void Rename_trims_the_name()
    {
        var tenant = NewTenant();

        tenant.Rename("  Ateliê Flora  ").IsSuccess.ShouldBeTrue();

        tenant.Name.ShouldBe("Ateliê Flora");
    }

    [Fact]
    public void Paid_plan_ends_the_grace_period_and_clears_the_pending_plan()
    {
        var tenant = NewTenant();
        tenant.AwaitSubscription("pre-1", TenantPlan.Pro);
        tenant.MarkPastDue(Now.AddDays(-3));

        tenant.SetPlan(TenantPlan.Pro, "pre-1", Now);

        tenant.Plan.ShouldBe(TenantPlan.Pro);
        tenant.SubscriptionId.ShouldBe("pre-1");
        tenant.PlanActivatedAt.ShouldBe(Now);
        tenant.PendingPlan.ShouldBeNull();
        tenant.PastDueSince.ShouldBeNull();
        tenant.DunningNoticesSent.ShouldBe(0);
    }

    [Fact]
    public void Going_back_to_free_clears_the_activation_date()
    {
        var tenant = NewTenant();
        tenant.SetPlan(TenantPlan.Pro, "pre-1", Now);

        tenant.SetPlan(TenantPlan.Free, null, Now.AddDays(30));

        tenant.Plan.ShouldBe(TenantPlan.Free);
        tenant.PlanActivatedAt.ShouldBeNull();
        tenant.SubscriptionId.ShouldBeNull();
    }

    [Fact]
    public void Custom_domain_granted_by_support_is_verified_and_downgrade_suspends_its_routing()
    {
        var tenant = NewTenant();
        var domain = CustomDomainName.Create("www.floradalis.com.br", "floruna.com.br").Value;

        tenant.GrantCustomDomain(domain, Now);

        tenant.CustomDomain.ShouldBe(domain.Value);
        tenant.CustomDomainVerified.ShouldBeTrue();
        tenant.CustomDomainVerifiedAt.ShouldBe(Now);

        tenant.SuspendCustomDomainRouting();

        tenant.CustomDomain.ShouldBe(domain.Value);
        tenant.CustomDomainVerified.ShouldBeFalse();
        tenant.CustomDomainVerifiedAt.ShouldBeNull();
    }
}
