using System.Text.Json.Nodes;
using Floruna.Application.Settings;

namespace Floruna.Application.UnitTests.Settings;

public sealed class ThemeSchemaTests
{
    [Fact]
    public void Defaults_fill_every_field_the_store_did_not_customize()
    {
        var theme = ThemeSchema.WithDefaults(new JsonObject { ["primaryColor"] = "#112233" });

        theme["primaryColor"]!.GetValue<string>().ShouldBe("#112233");
        theme["accentColor"]!.GetValue<string>().ShouldBe("#b8956a");
        theme["fontPreset"]!.GetValue<string>().ShouldBe("romantico");
        theme["logoUrl"]!.GetValue<string>().ShouldBe(string.Empty);
    }

    [Fact]
    public void Merge_changes_only_the_fields_sent_and_ignores_unknown_keys()
    {
        var stored = new JsonObject { ["primaryColor"] = "#112233", ["tagline"] = "Flores do dia" };
        var issues = new List<string>();

        var merged = ThemeSchema.Merge(stored, new JsonObject { ["accentColor"] = "#AABBCC", ["naoExiste"] = "x" }, issues)!;

        issues.ShouldBeEmpty();
        merged["primaryColor"]!.GetValue<string>().ShouldBe("#112233");
        merged["tagline"]!.GetValue<string>().ShouldBe("Flores do dia");
        merged["accentColor"]!.GetValue<string>().ShouldBe("#AABBCC");
        merged.ContainsKey("naoExiste").ShouldBeFalse();
    }

    [Fact]
    public void Merge_without_a_patch_changes_nothing()
    {
        ThemeSchema.Merge(new JsonObject(), null, []).ShouldBeNull();
    }

    [Theory]
    [InlineData("primaryColor", "vermelho")]
    [InlineData("fontPreset", "comic-sans")]
    [InlineData("productGridColumns", "7")]
    public void Merge_reports_invalid_values_and_keeps_the_stored_one(string key, string value)
    {
        var stored = new JsonObject { [key] = key == "primaryColor" ? "#112233" : null };
        var issues = new List<string>();

        var merged = ThemeSchema.Merge(stored, new JsonObject { [key] = value }, issues)!;

        issues.ShouldHaveSingleItem();
        merged[key]?.GetValue<string>().ShouldNotBe(value);
    }

    [Fact]
    public void Merge_limits_the_text_length()
    {
        var issues = new List<string>();

        ThemeSchema.Merge(new JsonObject(), new JsonObject { ["tagline"] = new string('a', 161) }, issues);

        issues.ShouldHaveSingleItem().ShouldContain("160");
    }
}
