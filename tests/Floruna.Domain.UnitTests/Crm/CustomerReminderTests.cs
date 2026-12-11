using Floruna.Domain.Crm;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Crm;

public sealed class CustomerReminderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Completing_a_yearly_reminder_never_lands_in_the_past()
    {
        var old = CustomerReminder.Create(TenantId.New(), "Ana@X.com", "Ana", string.Empty, "aniversario", new DateTimeOffset(2024, 3, 10, 0, 0, 0, TimeSpan.Zero), true, string.Empty, Now).Value;
        old.CustomerEmail.ShouldBe("ana@x.com");
        old.Complete(Now);
        old.NextDate.ShouldBe(new DateTimeOffset(2027, 3, 10, 0, 0, 0, TimeSpan.Zero));
        old.Active.ShouldBeTrue();
    }

    [Fact]
    public void Completing_a_one_off_reminder_deactivates_it_and_unknown_occasions_are_refused()
    {
        var once = CustomerReminder.Create(TenantId.New(), "a@x.com", "A", string.Empty, "casamento", Now, false, string.Empty, Now).Value;
        once.Complete(Now);
        once.Active.ShouldBeFalse();
        CustomerReminder.Create(TenantId.New(), "a@x.com", "A", string.Empty, "natal", Now, true, string.Empty, Now).IsFailure.ShouldBeTrue();
    }
}
