using Floruna.Domain.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Shipping;

public sealed class TaxDocumentTests
{
    [Theory]
    [InlineData("529.982.247-25")]
    [InlineData("52998224725")]
    public void Valid_cpf_is_accepted(string value) => TaxDocument.IsValidCpf(value).ShouldBeTrue();

    [Theory]
    [InlineData("529.982.247-24")]
    [InlineData("111.111.111-11")]
    [InlineData("1234")]
    [InlineData("")]
    public void Invalid_cpf_is_refused(string value) => TaxDocument.IsValidCpf(value).ShouldBeFalse();

    [Theory]
    [InlineData("11.222.333/0001-81")]
    [InlineData("11222333000181")]
    public void Valid_cnpj_is_accepted(string value) => TaxDocument.IsValidCnpj(value).ShouldBeTrue();

    [Theory]
    [InlineData("12.345.678/0001-99")]
    [InlineData("00000000000000")]
    public void Invalid_cnpj_is_refused(string value) => TaxDocument.IsValidCnpj(value).ShouldBeFalse();

    [Fact]
    public void Digits_strips_formatting() => TaxDocument.Digits("529.982.247-25").ShouldBe("52998224725");
}

public sealed class ShippingPackageTests
{
    [Fact]
    public void Empty_package_is_valid_because_the_fields_are_optional()
    {
        ShippingPackage.Empty.Validate().IsSuccess.ShouldBeTrue();
        ShippingPackage.Empty.IsEmpty.ShouldBeTrue();
        ShippingPackage.Empty.IsComplete.ShouldBeFalse();
    }

    [Fact]
    public void Complete_package_in_range_is_valid_and_has_volume()
    {
        var package = new ShippingPackage(800, 30, 20, 10);

        package.Validate().IsSuccess.ShouldBeTrue();
        package.IsComplete.ShouldBeTrue();
        package.VolumeCm3.ShouldBe(6_000);
    }

    [Theory]
    [InlineData(800, null, null, null)]
    [InlineData(null, 30, 20, 10)]
    [InlineData(800, 30, 20, null)]
    public void Partial_package_is_refused(int? weight, int? height, int? width, int? length) =>
        new ShippingPackage(weight, height, width, length).Validate().Error.ShouldBe(ShippingPackage.Partial);

    [Theory]
    [InlineData(0, 10, 10, 10)]
    [InlineData(30_001, 10, 10, 10)]
    [InlineData(500, 106, 10, 10)]
    [InlineData(500, 10, 0, 10)]
    [InlineData(500, 10, 10, -1)]
    public void Out_of_range_package_is_refused(int weight, int height, int width, int length) =>
        new ShippingPackage(weight, height, width, length).Validate().Error.ShouldBe(ShippingPackage.OutOfRange);
}

public sealed class ShippingSettingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static ShippingSettingsInput Valid(bool enabled = true) => new(
        enabled, "01001000", "Flor de Lírios", "oi@flordelirios.test", "(11) 99999-0000", "11222333000181",
        "Rua das Flores", "100", string.Empty, "Centro", "São Paulo", "sp", 2, new ShippingPackage(800, 30, 20, 10), ["1", "2", "2"],
        ShippingFallbackModes.FlatRate, string.Empty, LocalZonePriorities.Both);

    private static ShippingSettings Fresh() => ShippingSettings.CreateEmpty(TenantId.New(), Now);

    [Fact]
    public void New_settings_start_disabled_and_list_what_is_missing()
    {
        var settings = Fresh();

        settings.Enabled.ShouldBeFalse();
        settings.Readiness().Count.ShouldBe(5);
    }

    [Fact]
    public void Complete_input_enables_normalizes_and_deduplicates()
    {
        var settings = Fresh();

        settings.Apply(Valid(), Now).IsSuccess.ShouldBeTrue();

        settings.Enabled.ShouldBeTrue();
        settings.State.ShouldBe("SP");
        settings.SenderPhone.ShouldBe("11999990000");
        settings.EnabledServices.ShouldBe(["1", "2"]);
        settings.FallbackMessage.ShouldBe(ShippingSettings.DefaultFallbackMessage);
        settings.Readiness().ShouldBeEmpty();
    }

    [Fact]
    public void Enabling_with_missing_data_is_refused_but_keeps_the_rest_disabled()
    {
        var settings = Fresh();

        var result = settings.Apply(Valid() with { OriginZip = string.Empty, DefaultPackage = ShippingPackage.Empty }, Now);

        result.Error.Code.ShouldBe(ShippingErrors.IncompleteCode);
        result.Error.Issues.ShouldContain("CEP de origem");
        settings.Enabled.ShouldBeFalse();
        settings.SenderName.ShouldBe("Flor de Lírios");
    }

    [Fact]
    public void Saving_disabled_with_partial_data_is_allowed()
    {
        var settings = Fresh();

        settings.Apply(Valid(enabled: false) with { OriginZip = string.Empty }, Now).IsSuccess.ShouldBeTrue();

        settings.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void Invalid_sender_document_and_partial_package_are_refused_without_changing_anything()
    {
        var settings = Fresh();
        settings.Apply(Valid(), Now).IsSuccess.ShouldBeTrue();

        settings.Apply(Valid() with { SenderDocument = "12345678901" }, Now).Error.ShouldBe(ShippingErrors.InvalidDocument);
        settings.Apply(Valid() with { DefaultPackage = new ShippingPackage(800, null, null, null) }, Now).Error.ShouldBe(ShippingPackage.Partial);

        settings.SenderDocument.ShouldBe("11222333000181");
        settings.DefaultPackage.ShouldBe(new ShippingPackage(800, 30, 20, 10));
    }

    [Fact]
    public void Production_days_are_clamped()
    {
        var settings = Fresh();

        settings.Apply(Valid() with { ExtraProductionDays = 99 }, Now);

        settings.ExtraProductionDays.ShouldBe(ShippingSettings.MaxExtraProductionDays);
    }
}
