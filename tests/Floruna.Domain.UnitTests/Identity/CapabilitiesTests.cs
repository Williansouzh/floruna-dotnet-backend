using Floruna.Domain.Identity;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Identity;

public sealed class CapabilitiesTests
{
    private static readonly TenantId Store = TenantId.New();

    private static PermissionGrant Grant(string capability, GrantEffect effect) =>
        PermissionGrant.Create(Store, StaffUserId.New(), capability, effect, null, null, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Role_defaults_match_the_access_that_existed_before()
    {
        Capabilities.DefaultsFor(Roles.Master).Count.ShouldBe(Capabilities.Catalog.Count);
        Capabilities.DefaultsFor(Roles.Manager).ShouldNotContain(Capabilities.TeamManage);
        Capabilities.DefaultsFor(Roles.Manager).Count.ShouldBe(Capabilities.Catalog.Count - 1);
        Capabilities.DefaultsFor(Roles.Cashier).ShouldBe([Capabilities.PosOperate]);
        Capabilities.DefaultsFor(Roles.Customer).ShouldBeEmpty();
    }

    [Fact]
    public void Allow_adds_to_the_role_default_and_deny_removes_from_it()
    {
        var cashier = Capabilities.Effective(Roles.Cashier, [Grant(Capabilities.OrdersRefund, GrantEffect.Allow)]);
        cashier.ShouldBe([Capabilities.PosOperate, Capabilities.OrdersRefund], ignoreOrder: true);

        var manager = Capabilities.Effective(Roles.Manager, [Grant(Capabilities.OrdersRefund, GrantEffect.Deny)]);
        manager.ShouldNotContain(Capabilities.OrdersRefund);
        manager.ShouldContain(Capabilities.OrdersManage);
    }

    [Fact]
    public void Superadmin_ignores_grants()
    {
        Capabilities.Effective(Roles.SuperAdmin, [Grant(Capabilities.TeamManage, GrantEffect.Deny)]).ShouldContain(Capabilities.TeamManage);
    }

    [Fact]
    public void Deciding_again_overwrites_the_grant_and_truncates_the_reason()
    {
        var grant = Grant(Capabilities.FinanceRead, GrantEffect.Allow);

        grant.Decide(GrantEffect.Deny, Guid.NewGuid(), new string('x', 500), DateTimeOffset.UnixEpoch.AddDays(1));

        grant.Effect.ShouldBe(GrantEffect.Deny);
        grant.Reason.Length.ShouldBe(200);
    }
}
