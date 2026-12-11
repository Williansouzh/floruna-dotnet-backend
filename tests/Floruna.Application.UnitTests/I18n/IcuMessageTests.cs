using Floruna.Application.I18n;

namespace Floruna.Application.UnitTests.I18n;

public sealed class IcuMessageTests
{
    private static IReadOnlyDictionary<string, object?> Args(params (string, object?)[] values) => values.ToDictionary(v => v.Item1, v => v.Item2);

    [Fact]
    public void Simple_arguments_are_replaced_and_bold_becomes_plain_text() =>
        IcuMessage.Format("pt-BR", "Olá, {name}! Vale <b>10 minutos</b>.", Args(("name", "Ana"))).ShouldBe("Olá, Ana! Vale 10 minutos.");

    [Fact]
    public void A_missing_argument_keeps_its_placeholder() =>
        IcuMessage.Format("pt-BR", "Oi {name}", null).ShouldBe("Oi {name}");

    [Theory]
    [InlineData("pt-BR", 0, "ainda hoje")]
    [InlineData("pt-BR", 1, "ainda hoje")]
    [InlineData("pt-BR", 5, "nos próximos 5 dias")]
    [InlineData("en-US", 1, "tomorrow-ish")]
    [InlineData("en-US", 0, "in 0 days")]
    public void Plural_picks_exact_then_category_and_hash_is_the_number(string locale, int days, string expected)
    {
        var message = locale == "pt-BR"
            ? "{n, plural, =0 {ainda hoje} one {ainda hoje} other {nos próximos # dias}}"
            : "{n, plural, one {tomorrow-ish} other {in # days}}";
        IcuMessage.Format(locale, message, Args(("n", days))).ShouldBe(expected);
    }

    [Fact]
    public void Select_picks_the_branch_or_other_and_branches_can_nest_arguments()
    {
        const string message = "{tone, select, romantico {Que bom ter você, {name}} other {Olá, {name}}}";
        IcuMessage.Format("pt-BR", message, Args(("tone", "romantico"), ("name", "Ana"))).ShouldBe("Que bom ter você, Ana");
        IcuMessage.Format("pt-BR", message, Args(("tone", "x"), ("name", "Ana"))).ShouldBe("Olá, Ana");
    }

    [Theory]
    [InlineData("Olá {name")]
    [InlineData("Olá }")]
    [InlineData("{n, plural, =0 {a}}")]
    [InlineData("{n, foo, other {a}}")]
    public void Broken_messages_come_back_raw_instead_of_throwing(string message) =>
        IcuMessage.Format("pt-BR", message, Args(("n", 1), ("name", "x"))).ShouldBe(message);
}
