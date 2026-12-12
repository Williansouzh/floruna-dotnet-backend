using Floruna.Domain.Loyalty;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Loyalty;

public sealed class LoyaltyPointsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static LoyaltyAccount Account() => LoyaltyAccount.Open(TenantId.New(), "bia@cliente.com.br", Now);

    [Fact]
    public void Points_and_cashback_are_separate_balances_and_cashback_redemption_never_touches_points()
    {
        var account = Account();
        account.Earn(1_000, Now.AddDays(30), "cashback:earn:1", "", Now);
        account.Earn(300, Now.AddDays(30), "points:earn:1", "", Now, LoyaltyCurrency.Points);

        account.CashbackBalance.ShouldBe(1_000);
        account.PointsBalance.ShouldBe(300);
        account.Redeem(1_200, "r", "", Now).Error.ShouldBe(LoyaltyErrors.InsufficientBalance); // os pontos não pagam cashback
        account.Redeem(1_000, "r", "", Now).IsSuccess.ShouldBeTrue();
        account.PointsBalance.ShouldBe(300);
    }

    [Fact]
    public void Revoking_takes_only_what_is_left_of_the_earned_lot_and_records_it()
    {
        var account = Account();
        account.Earn(1_000, null, "cashback:earn:7", "", Now);
        account.Redeem(400, "r", "", Now);

        account.RevokeEarned("cashback:earn:7", "Pedido cancelado", Now).ShouldBe(600);
        account.RevokeEarned("cashback:earn:7", "Pedido cancelado", Now).ShouldBe(0); // idempotente
        account.CashbackBalance.ShouldBe(0);
        account.NewEntries.Last().Kind.ShouldBe(LoyaltyEntryKind.Revoke);
        account.NewEntries.Last().Amount.ShouldBe(-600);
    }

    [Fact]
    public void Expiration_and_opt_out_cover_both_currencies()
    {
        var account = Account();
        account.Earn(500, Now.AddDays(-1), "c", "", Now.AddDays(-10));
        account.Earn(200, Now.AddDays(-1), "p", "", Now.AddDays(-10), LoyaltyCurrency.Points);
        account.Earn(100, Now.AddDays(10), "p2", "", Now, LoyaltyCurrency.Points);

        account.ExpireCredits(Now).ShouldBe(700);
        account.PointsBalance.ShouldBe(100);
        account.NewEntries.Where(e => e.Kind == LoyaltyEntryKind.Expire).Select(e => e.Currency).ShouldBe([LoyaltyCurrency.Cashback, LoyaltyCurrency.Points], ignoreOrder: true);

        account.OptOut(Now);
        account.PointsBalance.ShouldBe(0);
    }

    [Fact]
    public void Purchase_promotes_once_and_undo_demotes()
    {
        var account = Account();
        var tiers = LoyaltyTiers.Defaults;

        account.RecordPurchase(10_000, ["buques"], tiers, Now).ShouldBeTrue(); // semente
        account.DomainEvents.OfType<LoyaltyTierReached>().Single().TierKey.ShouldBe("semente");
        account.RecordPurchase(10_000, ["buques"], tiers, Now).ShouldBeFalse(); // 2 pedidos: ainda semente

        account.UndoPurchase(10_000, tiers);
        account.UndoPurchase(10_000, tiers);
        account.TierKey.ShouldBe(string.Empty);
        account.OrdersCount.ShouldBe(0);
    }

    [Fact]
    public void Opt_in_rule_category_cashback_and_review_table_follow_the_nest()
    {
        var program = LoyaltyProgram.DefaultFor(TenantId.New());
        var extras = program.Extras with
        {
            CashbackByCategory = [new CategoryCashback("eventos", 0)],
            ReviewPoints = new ReviewPointsTable(1, 50, 100, 150, 200, 100),
        };
        program.Update(new LoyaltyProgramSpec(true, 5, 500, 0, StackingMode.BestOf, 30, 50, false, LoyaltyTiers.Defaults, extras)).IsSuccess.ShouldBeTrue();

        var account = Account();
        program.CanAccrue(account).ShouldBeFalse(); // padrão: exige adesão
        account.OptIn(Now);
        program.CanAccrue(account).ShouldBeTrue();

        program.CashbackPercentFor("eventos").ShouldBe(0);
        program.CashbackPercentFor("buques").ShouldBe(5);
        program.CashbackExpiry(Now).ShouldBeNull(); // 0 dias = não expira

        program.ReviewPoints.PointsFor(0, hasPhoto: false).ShouldBe(1);
        program.ReviewPoints.PointsFor(10, hasPhoto: false).ShouldBe(50);
        program.ReviewPoints.PointsFor(100, hasPhoto: false).ShouldBe(100);
        program.ReviewPoints.PointsFor(10, hasPhoto: true).ShouldBe(150);
        program.ReviewPoints.PointsFor(100, hasPhoto: true).ShouldBe(200);
    }
}
