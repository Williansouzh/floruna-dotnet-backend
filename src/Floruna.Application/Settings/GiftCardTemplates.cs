using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Floruna.Domain.Ordering;
using Floruna.SharedKernel;

namespace Floruna.Application.Settings;

/// <summary>
/// Modelos de cartão da loja (<c>settings.giftCardTemplates</c>): a foto real da frente e do verso, onde a mensagem
/// cabe e se a loja imprime ou escreve à mão. O checkout desenha a prévia 3D com eles e o pedido guarda uma CÓPIA
/// do escolhido. Regras iguais às do DTO do Nest (<c>GiftCardTemplateDto</c>).
/// </summary>
public static partial class GiftCardTemplates
{
    public const int Max = 8;

    public static readonly Error Unavailable = Error.Validation(
        "VALIDATION_ERROR", "O modelo de cartão escolhido não está mais disponível. Escolha outro modelo.");

    private static readonly string[] Finishes = ["printed", "handwritten"];

    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal)
    {
        "id", "name", "frontImage", "backImage", "finish", "textBox", "inkColor", "widthMm", "heightMm", "active",
    };

    private static readonly HashSet<string> BoxKeys = new(StringComparer.Ordinal) { "x", "y", "w", "h" };

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>
    /// Lê <c>giftCardTemplates</c> do corpo do PUT. Ausente = não mexer (<c>null</c>). A lista vem inteira e
    /// substitui a anterior; volta NORMALIZADA (cor em minúsculas, área do texto cortada na borda do verso).
    /// </summary>
    public static JsonArray? Read(JsonObject body, List<string> issues)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(issues);
        if (!body.TryGetPropertyValue("giftCardTemplates", out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonArray array || array.Count > Max)
        {
            issues.Add($"giftCardTemplates deve ser uma lista de até {Max} itens.");
            return null;
        }

        var result = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            if (Normalize(item) is not { } template)
            {
                issues.Add("giftCardTemplates: modelo inválido (id, nome, foto da frente, acabamento, área do texto, cor e tamanho).");
                return null;
            }

            // O pedido referencia o modelo pelo id: dois iguais tornariam a escolha ambígua.
            if (!ids.Add(template["id"]!.GetValue<string>()))
            {
                issues.Add("giftCardTemplates não pode repetir o mesmo id.");
                return null;
            }

            result.Add(template);
        }

        return result;
    }

    /// <summary>
    /// Copia para o pedido o modelo escolhido. Sem <paramref name="templateId"/>, o cartão é só texto. Com um id que
    /// não existe ou foi desligado, o pedido é RECUSADO: a prévia mostrou um cartão, e entregar outro é a mesma
    /// promessa quebrada que o frete cotado evita (D-016).
    /// </summary>
    public static Result<GiftCardTemplateSnapshot?> Resolve(string? templatesJson, string? templateId)
    {
        if (string.IsNullOrEmpty(templateId))
        {
            return (GiftCardTemplateSnapshot?)null;
        }

        var templates = Parse(templatesJson);
        var chosen = templates.OfType<JsonObject>().FirstOrDefault(t =>
            Str(t, "id") == templateId && t["active"] is JsonValue a && a.TryGetValue<bool>(out var active) && active);
        if (chosen is null || Normalize(chosen) is not { } template)
        {
            return Unavailable;
        }

        var box = template["textBox"]!.AsObject();
        return new GiftCardTemplateSnapshot(
            Str(template, "id")!,
            Str(template, "name")!,
            Str(template, "frontImage")!,
            Str(template, "backImage")!,
            Str(template, "finish")!,
            new GiftCardTextBox(Num(box, "x")!.Value, Num(box, "y")!.Value, Num(box, "w")!.Value, Num(box, "h")!.Value),
            Str(template, "inkColor")!,
            Num(template, "widthMm")!.Value,
            Num(template, "heightMm")!.Value);
    }

    private static JsonArray Parse(string? json)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json) as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>O modelo válido, com as chaves na ordem do contrato; <c>null</c> se qualquer campo for inválido.</summary>
    private static JsonObject? Normalize(JsonNode? item)
    {
        if (item is not JsonObject t || t.Any(p => !Keys.Contains(p.Key)) || t["textBox"] is not JsonObject box || box.Any(p => !BoxKeys.Contains(p.Key)))
        {
            return null;
        }

        var id = Str(t, "id");
        var name = Str(t, "name");
        var front = Str(t, "frontImage");
        var back = Str(t, "backImage");
        var finish = Str(t, "finish");
        var ink = Str(t, "inkColor");
        var (x, y, w, h) = (Num(box, "x"), Num(box, "y"), Num(box, "w"), Num(box, "h"));
        var (width, height) = (Num(t, "widthMm"), Num(t, "heightMm"));
        var valid = IsValidId(id)
            && name is { Length: >= 1 and <= 40 }
            && front is { Length: <= 500 } && ImagePattern().IsMatch(front)
            && back is { Length: <= 500 } && (back.Length == 0 || ImagePattern().IsMatch(back))
            && finish is not null && Finishes.Contains(finish)
            && ink is not null && HexPattern().IsMatch(ink)
            && x is >= 0 and <= 90 && y is >= 0 and <= 90
            && w is >= 10 and <= 100 && h is >= 10 and <= 100
            && width is >= 50 and <= 250 && height is >= 50 and <= 250
            && t["active"] is JsonValue a && a.TryGetValue<bool>(out _);
        if (!valid)
        {
            return null;
        }

        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["frontImage"] = front,
            ["backImage"] = back,
            ["finish"] = finish,
            // A área do texto nunca passa da borda do verso.
            ["textBox"] = new JsonObject { ["x"] = x, ["y"] = y, ["w"] = Math.Min(w!.Value, 100 - x!.Value), ["h"] = Math.Min(h!.Value, 100 - y!.Value) },
            ["inkColor"] = ink!.ToLowerInvariant(),
            ["widthMm"] = width,
            ["heightMm"] = height,
            ["active"] = t["active"]!.GetValue<bool>(),
        };
    }

    private static string? Str(JsonObject item, string key) =>
        item[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // Pelo texto JSON: vale para o número lido da requisição e para o criado em memória (que não converte de tipo).
    private static decimal? Num(JsonObject item, string key) =>
        item[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    [GeneratedRegex("^[a-z0-9-]{1,40}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^(/\S*|https://\S+)$")]
    private static partial Regex ImagePattern();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexPattern();
}
