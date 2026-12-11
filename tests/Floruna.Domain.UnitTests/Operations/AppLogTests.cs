using Floruna.Domain.Operations;

namespace Floruna.Domain.UnitTests.Operations;

public sealed class AppLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_log_keeps_its_fields_and_normalizes_missing_ones_to_empty_text()
    {
        var log = AppLog.Record(AppLogLevels.Error, "Orders", "falhou", "at X", "loja-a", "req-1", Now);
        var bare = AppLog.Record(AppLogLevels.Warn, null, null, null, null, null, Now);

        log.Level.ShouldBe("error");
        log.TenantSlug.ShouldBe("loja-a");
        log.RequestId.ShouldBe("req-1");
        log.CreatedAt.ShouldBe(Now);
        bare.Context.ShouldBeEmpty();
        bare.Message.ShouldBeEmpty();
        bare.Stack.ShouldBeEmpty();
    }

    [Fact]
    public void Message_and_stack_are_truncated_with_an_ellipsis()
    {
        var log = AppLog.Record(AppLogLevels.Fatal, "X", new string('a', 5_000), new string('b', 20_000), null, null, Now);

        log.Message.Length.ShouldBe(AppLog.MaxMessage + 1);
        log.Message.ShouldEndWith("…");
        log.Stack.Length.ShouldBe(AppLog.MaxStack + 1);
    }

    [Fact]
    public void Only_warnings_and_worse_are_known_levels_and_retention_is_two_weeks()
    {
        AppLogLevels.All.ShouldBe(["warn", "error", "fatal"]);
        AppLogLevels.Retention.ShouldBe(TimeSpan.FromDays(14));
    }
}
