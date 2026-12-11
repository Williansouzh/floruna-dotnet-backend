using System.Text.Json.Nodes;
using Floruna.Application.Settings;

namespace Floruna.Application.UnitTests.Settings;

public sealed class GiftCardTemplatesTests
{
    private static JsonObject Template(string id = "rosas", bool active = true, string ink = "#3B2A24", double x = 12, double w = 76) => new()
    {
        ["id"] = id,
        ["name"] = "Rosas brancas",
        ["frontImage"] = "/cartoes/rosas.jpg",
        ["backImage"] = "",
        ["finish"] = "printed",
        ["textBox"] = new JsonObject { ["x"] = x, ["y"] = 16, ["w"] = w, ["h"] = 70 },
        ["inkColor"] = ink,
        ["widthMm"] = 100,
        ["heightMm"] = 140,
        ["active"] = active,
    };

    private static (JsonArray? List, List<string> Issues) Read(params JsonNode[] templates)
    {
        var issues = new List<string>();
        var list = GiftCardTemplates.Read(new JsonObject { ["giftCardTemplates"] = new JsonArray(templates) }, issues);
        return (list, issues);
    }

    [Fact]
    public void Absent_list_means_do_not_touch()
    {
        var issues = new List<string>();
        GiftCardTemplates.Read(new JsonObject(), issues).ShouldBeNull();
        issues.ShouldBeEmpty();
    }

    [Fact]
    public void Normalizes_the_ink_and_clips_the_text_area_at_the_edge()
    {
        var (list, issues) = Read(Template(ink: "#AABBCC", x: 40, w: 90));

        issues.ShouldBeEmpty();
        var saved = list!.Single()!.AsObject();
        saved["inkColor"]!.GetValue<string>().ShouldBe("#aabbcc");
        saved["textBox"]!["w"]!.GetValue<decimal>().ShouldBe(60m);
    }

    [Theory]
    [InlineData("id", "Com Espaço")]
    [InlineData("frontImage", "javascript:alert(1)")]
    [InlineData("finish", "carimbo")]
    [InlineData("inkColor", "vermelho")]
    [InlineData("name", "")]
    public void Rejects_invalid_fields(string field, string value)
    {
        var template = Template();
        template[field] = value;
        var (list, issues) = Read(template);
        list.ShouldBeNull();
        issues.ShouldNotBeEmpty();
    }

    [Fact]
    public void Rejects_unknown_keys_numbers_out_of_range_duplicates_and_long_lists()
    {
        var extra = Template();
        extra["price"] = 10;
        Read(extra).Issues.ShouldNotBeEmpty();

        var small = Template();
        small["widthMm"] = 20;
        Read(small).Issues.ShouldNotBeEmpty();

        var asText = Template();
        asText["heightMm"] = "140";
        Read(asText).Issues.ShouldNotBeEmpty();

        Read(Template(), Template()).Issues.ShouldContain("giftCardTemplates não pode repetir o mesmo id.");
        Read([.. Enumerable.Range(0, 9).Select(i => (JsonNode)Template($"m{i}"))]).Issues.ShouldNotBeEmpty();
    }

    [Fact]
    public void Resolve_copies_the_active_template_and_refuses_a_disabled_or_missing_one()
    {
        var json = new JsonArray(Template("rosas"), Template("peonias", active: false)).ToJsonString();

        GiftCardTemplates.Resolve(json, null).Value.ShouldBeNull();
        var copy = GiftCardTemplates.Resolve(json, "rosas").Value!;
        copy.Name.ShouldBe("Rosas brancas");
        copy.TextBox.X.ShouldBe(12m);
        copy.InkColor.ShouldBe("#3b2a24");
        copy.WidthMm.ShouldBe(100m);

        GiftCardTemplates.Resolve(json, "peonias").Error.ShouldBe(GiftCardTemplates.Unavailable);
        GiftCardTemplates.Resolve(json, "nao-existe").Error.ShouldBe(GiftCardTemplates.Unavailable);
        GiftCardTemplates.Resolve("[]", "rosas").Error.ShouldBe(GiftCardTemplates.Unavailable);
    }
}
