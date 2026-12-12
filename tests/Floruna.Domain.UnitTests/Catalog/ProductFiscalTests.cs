using Floruna.Domain.Catalog;

namespace Floruna.Domain.UnitTests.Catalog;

public sealed class ProductFiscalTests
{
    private static readonly ProductFiscal Complete = new("06031900", string.Empty, "0", "5102", "102", string.Empty, "UN");

    [Fact]
    public void Complete_needs_ncm_cfop_origin_unit_and_csosn_or_cst()
    {
        Complete.IsComplete.ShouldBeTrue();
        (Complete with { Csosn = string.Empty, Cst = "00" }).IsComplete.ShouldBeTrue();
        (Complete with { Csosn = string.Empty }).IsComplete.ShouldBeFalse();
        (Complete with { Ncm = string.Empty }).IsComplete.ShouldBeFalse();
        (Complete with { Cfop = " " }).IsComplete.ShouldBeFalse();
        (Complete with { Origem = string.Empty }).IsComplete.ShouldBeFalse();
        (Complete with { Unidade = string.Empty }).IsComplete.ShouldBeFalse();
        ProductFiscal.Empty.IsComplete.ShouldBeFalse();
        ProductFiscal.Empty.Unidade.ShouldBe("UN");
    }

    [Fact]
    public void Normalized_trims_every_field()
    {
        new ProductFiscal(" 06031900 ", "", " 0", "5102 ", "102", "", " un ").Normalized()
            .ShouldBe(new ProductFiscal("06031900", "", "0", "5102", "102", "", "un"));
    }
}
