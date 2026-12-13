using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Floruna.Application.Settings;

/// <summary>
/// Esquema do tema da loja (<c>StoreTheme</c> do Nest): chave, tipo, limite e padrão. Mesmos nomes, mesmos
/// valores padrão e mesmas listas de opções, porque o front lê estes campos em toda página da vitrine.
/// </summary>
internal static partial class ThemeSchema
{
    private sealed record Field(string Key, string Kind, string? Default, int Max = 0, string[]? Options = null);

    private const string Hex = "hex";
    private const string Text = "text";
    private const string Choice = "enum";
    private const string List = "list";

    private static readonly string[] OnOff = ["on", "off"];

    private static readonly Field[] Fields =
    [
        new("primaryColor", Hex, "#5c1a2a"),
        new("accentColor", Hex, "#b8956a"),
        new("backgroundColor", Hex, "#f3ede4"),
        new("logoUrl", Text, "", 500),
        new("tagline", Text, "", 160),
        new("heroTitle", Text, "", 120),
        new("heroSubtitle", Text, "", 240),
        new("heroImage", Text, "", 500),
        new("heroEyebrow", Text, "", 80),
        new("heroCtaLabel", Text, "", 40),
        new("heroCtaHref", Text, "", 200),
        new("heroSecondaryCta", Choice, "on", Options: OnOff),
        new("heroSecondaryCtaLabel", Text, "", 40),
        new("heroSecondaryCtaHref", Text, "", 200),
        new("instagramUrl", Text, "", 300),
        new("facebookUrl", Text, "", 300),
        new("fontPreset", Choice, "romantico", Options: ["romantico", "elegante", "moderno", "classico", "contemporaneo", "editorial", "urbano"]),
        new("cornerStyle", Choice, "reto", Options: ["romantico", "suave", "reto"]),
        new("heroStyle", Choice, "imersivo", Options: ["padrao", "padrao_invertido", "imersivo", "minimal", "lateral_duplo", "split_sangrado", "faixa_compacta", "moldura", "em_flor", "flor_centro", "flor_cheia", "flor_editorial", "flor_slides"]),
        new("heroAlign", Choice, "auto", Options: ["auto", "esquerda", "centro", "direita"]),
        new("heroVerticalAlign", Choice, "auto", Options: ["auto", "topo", "meio", "base"]),
        new("heroHeight", Choice, "auto", Options: ["auto", "compacto", "medio", "cheio"]),
        new("heroOverlay", Choice, "medio", Options: ["nenhum", "leve", "medio", "forte"]),
        new("heroFontPreset", Choice, "herdar", Options: ["herdar", "romantico", "elegante", "moderno", "classico", "contemporaneo", "editorial", "urbano"]),
        new("heroTitleAccent", Choice, "on", Options: OnOff),
        new("announcementText", Text, "", 160),
        new("faviconUrl", Text, "", 500),
        new("footerHours", Text, "", 160),
        new("footerAddress", Text, "", 200),
        new("announcementBg", Text, "", 7),
        new("manifestoText", Text, "", 280),
        new("ctaTitle", Text, "", 120),
        new("ctaSubtitle", Text, "", 200),
        new("productGridColumns", Choice, "3", Options: ["2", "3", "4"]),
        new("headerLogoPosition", Choice, "left", Options: ["left", "center"]),
        new("headerBrand", Choice, "auto", Options: ["auto", "logo", "name", "both"]),
        new("headerStyle", Choice, "transparent", Options: ["transparent", "solid"]),
        new("productCardStyle", Choice, "clean", Options: ["clean", "border", "shadow", "editorial"]),
        new("contentDensity", Choice, "balanced", Options: ["airy", "balanced", "compact"]),
        new("productImageRatio", Choice, "portrait45", Options: ["square", "portrait45", "portrait34", "landscape"]),
        new("stickyHeader", Choice, "on", Options: OnOff),
        new("cardHover", Choice, "zoom", Options: ["zoom", "swap", "overlay", "none"]),
        new("storiesLayout", Choice, "carousel", Options: ["carousel", "marquee"]),
        new("collectionsLayout", Choice, "grid", Options: ["grid", "accordion"]),
        new("collectionImages", List, null, 3),
        new("storyImages", List, null, 5),
        new("brandTone", Choice, "", Options: ["", "romantico", "sobrio", "corporativo", "botanico", "festivo"]),
        new("motion", Choice, "full", Options: ["full", "subtle", "off"]),
        new("loaderStyle", Choice, "petala", Options: ["petala", "floral", "pulso", "linha", "ponto", "shimmer"]),
        new("loaderColor", Choice, "primary", Options: ["primary", "accent", "custom"]),
        new("loaderColorCustom", Text, "", 7),
        new("loaderText", Text, "", 60),
        new("loaderTextEnabled", Choice, "on", Options: OnOff),
        new("loaderSpeed", Choice, "normal", Options: ["slow", "normal", "fast"]),
        new("skeletonEnabled", Choice, "on", Options: OnOff),
        new("skeletonTint", Choice, "background", Options: ["background", "primary", "custom"]),
        new("skeletonColorCustom", Text, "", 7),
        new("buttonLoaderStyle", Choice, "spinner", Options: ["spinner", "dots", "text", "none"]),
        new("pageLoaderEnabled", Choice, "on", Options: OnOff),
    ];

    public const string HexMessage = "Cor inválida: use o formato #rrggbb.";

    /// <summary>Tema completo: o que a loja personalizou por cima dos padrões.</summary>
    public static JsonObject WithDefaults(JsonObject? stored)
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            if (stored is not null && stored.TryGetPropertyValue(field.Key, out var value) && value is not null)
            {
                result[field.Key] = value.DeepClone();
            }
            else
            {
                result[field.Key] = field.Kind == List ? new JsonArray() : JsonValue.Create(field.Default);
            }
        }

        return result;
    }

    /// <summary>
    /// Mescla o patch do PUT por campo (atualizar só a cor primária não apaga o resto da identidade visual).
    /// Chave desconhecida é ignorada (o Nest descarta com whitelist). Devolve as violações no formato de issues.
    /// </summary>
    public static JsonObject? Merge(JsonObject? stored, JsonObject? patch, List<string> issues)
    {
        if (patch is null)
        {
            return null;
        }

        var merged = stored is null ? new JsonObject() : (JsonObject)stored.DeepClone();
        foreach (var field in Fields)
        {
            if (!patch.TryGetPropertyValue(field.Key, out var value) || value is null)
            {
                continue;
            }

            var validated = Validate(field, value, issues);
            if (validated is not null)
            {
                merged[field.Key] = validated;
            }
        }

        return merged;
    }

    private static JsonNode? Validate(Field field, JsonNode value, List<string> issues)
    {
        switch (field.Kind)
        {
            case List:
                if (value is not JsonArray array || array.Count > field.Max || array.Any(i => i is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length > 500))
                {
                    issues.Add($"theme.{field.Key} deve ser uma lista de até {field.Max} textos de até 500 caracteres.");
                    return null;
                }

                return array.DeepClone();
            default:
                if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text))
                {
                    issues.Add($"theme.{field.Key} deve ser um texto.");
                    return null;
                }

                if (field.Kind == Hex && !HexColor().IsMatch(text))
                {
                    issues.Add(HexMessage);
                    return null;
                }

                if (field.Kind == Text && text.Length > field.Max)
                {
                    issues.Add($"theme.{field.Key} deve ter no máximo {field.Max} caracteres.");
                    return null;
                }

                if (field.Kind == Choice && !field.Options!.Contains(text, StringComparer.Ordinal))
                {
                    issues.Add($"theme.{field.Key} deve ser um destes valores: {string.Join(", ", field.Options!.Where(o => o.Length > 0))}.");
                    return null;
                }

                return JsonValue.Create(text);
        }
    }

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();
}
