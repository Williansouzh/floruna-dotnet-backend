using Floruna.Application.Shipping;
using Shouldly;

namespace Floruna.Application.UnitTests.Shipping;

public sealed class MelhorEnvioInsuranceTests
{
    [Theory]
    [InlineData(5_000, true, 5_000)]
    [InlineData(10_000, true, 10_000)]
    [InlineData(24_000, true, 10_000)]
    [InlineData(24_000, false, 24_000)]
    public void Non_commercial_shipments_are_insured_up_to_100_reais_only(long subtotalCents, bool nonCommercial, long expected) =>
        MelhorEnvioInsurance.Declared(subtotalCents, nonCommercial).ShouldBe(expected);
}
