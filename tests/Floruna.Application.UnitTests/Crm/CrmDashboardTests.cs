using Floruna.Application.Abstractions;
using Floruna.Application.Crm;
using Floruna.Domain.Crm;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Floruna.Application.UnitTests.Crm;

public sealed class CrmDashboardTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Contacts_are_grouped_by_email_case_insensitively_and_ranked_by_lifetime_value()
    {
        var repository = Substitute.For<ICrmRepository>();
        repository.PaidOrdersWithEmailAsync(Arg.Any<CancellationToken>()).Returns(new List<CrmOrderFact>
        {
            new("Ana@Exemplo.com", "Ana", "1111", 5_000, Day),
            new("ana@exemplo.com", "Ana Paula", "2222", 7_000, Day.AddDays(2)),
            new("bia@exemplo.com", "Bia", "3333", 20_000, Day.AddDays(1)),
        });
        repository.ActiveRemindersAsync(Arg.Any<CancellationToken>()).Returns(new List<CustomerReminder>());
        var handler = new CrmHandlers(repository, Substitute.For<IUnitOfWork>(), new TenantContext(), new FakeTimeProvider(Day));

        var dashboard = (await handler.Handle(new GetCrmDashboardQuery(), default)).Value;

        dashboard.Contacts.Select(c => c.Email).ShouldBe(["bia@exemplo.com", "ana@exemplo.com"]);
        var ana = dashboard.Contacts[1];
        (ana.Orders, ana.LifetimeValue, ana.Name, ana.Phone).ShouldBe((2L, 12_000L, "Ana Paula", "2222"));
        ana.LastOrderAt.ShouldStartWith("2026-12-03");
    }
}
