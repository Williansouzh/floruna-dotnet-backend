using Floruna.Domain.Shipping;

namespace Floruna.Domain.UnitTests.Shipping;

public sealed class PackageConsolidatorTests
{
    private static readonly ShippingPackage Default = new(500, 10, 20, 20);

    [Fact]
    public void One_unit_keeps_its_own_package()
    {
        var result = PackageConsolidator.Consolidate([new ShippingLine(new ShippingPackage(800, 30, 20, 10), 1)], Default);

        result.Value.ShouldBe(new ShippingPackage(800, 30, 20, 10));
    }

    [Fact]
    public void Several_units_sum_the_weight_stack_the_height_and_keep_the_widest_base()
    {
        var lines = new[]
        {
            new ShippingLine(new ShippingPackage(800, 30, 20, 10), 2),
            new ShippingLine(new ShippingPackage(300, 5, 25, 8), 1),
        };

        PackageConsolidator.Consolidate(lines, Default).Value.ShouldBe(new ShippingPackage(1_900, 65, 25, 10));
    }

    [Fact]
    public void A_product_without_measures_uses_the_store_default()
    {
        var lines = new[] { new ShippingLine(null, 2), new ShippingLine(ShippingPackage.Empty, 1) };

        PackageConsolidator.Consolidate(lines, Default).Value.ShouldBe(new ShippingPackage(1_500, 30, 20, 20));
    }

    [Fact]
    public void Without_measures_and_without_a_default_it_cannot_be_quoted()
    {
        PackageConsolidator.Consolidate([new ShippingLine(null, 1)], ShippingPackage.Empty).Error.ShouldBe(PackageConsolidator.MissingMeasures);
    }

    [Fact]
    public void A_tall_stack_grows_the_base_instead_and_never_loses_volume()
    {
        var lines = new[] { new ShippingLine(new ShippingPackage(200, 30, 40, 40), 5) }; // pilha de 150 cm: passa do limite

        var result = PackageConsolidator.Consolidate(lines, Default).Value;

        result.HeightCm.ShouldBe(ShippingPackage.MaxSideCm);
        result.Validate().IsSuccess.ShouldBeTrue();
        result.VolumeCm3.ShouldBeGreaterThanOrEqualTo(5L * 30 * 40 * 40);
        result.WeightGrams.ShouldBe(1_000);
    }

    [Fact]
    public void Too_heavy_or_too_voluminous_does_not_fit_in_one_package()
    {
        PackageConsolidator.Consolidate([new ShippingLine(new ShippingPackage(10_000, 10, 10, 10), 4)], Default).Error.ShouldBe(PackageConsolidator.TooBig);
        PackageConsolidator.Consolidate([new ShippingLine(new ShippingPackage(100, 100, 100, 100), 3)], Default).Error.ShouldBe(PackageConsolidator.TooBig);
    }

    [Fact]
    public void An_empty_cart_cannot_be_quoted()
    {
        PackageConsolidator.Consolidate([], Default).IsFailure.ShouldBeTrue();
    }
}

public sealed class ShippingConnectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static ShippingConnection Connected() =>
        ShippingConnection.Create(Floruna.SharedKernel.TenantId.New(), "sandbox", "enc-access", "enc-refresh", Now.AddDays(30), Now.AddDays(45), Now);

    [Fact]
    public void A_new_connection_is_usable()
    {
        var connection = Connected();

        connection.IsUsable.ShouldBeTrue();
        connection.Status.ShouldBe(ShippingConnectionStates.Connected);
    }

    [Fact]
    public void Needing_reauth_drops_the_tokens_and_rotating_brings_it_back()
    {
        var connection = Connected();

        connection.MarkNeedsReauth(Now);
        connection.IsUsable.ShouldBeFalse();
        connection.AccessTokenEncrypted.ShouldBeEmpty();
        connection.RefreshTokenEncrypted.ShouldBeEmpty();

        connection.Rotate("a2", "r2", Now.AddDays(30), Now.AddDays(45), Now);
        connection.IsUsable.ShouldBeTrue();
    }

    [Fact]
    public void Changing_the_environment_invalidates_the_old_tokens()
    {
        var connection = Connected();

        connection.ChangeEnvironment("production", Now);

        connection.Environment.ShouldBe("production");
        connection.IsUsable.ShouldBeFalse();
    }
}
