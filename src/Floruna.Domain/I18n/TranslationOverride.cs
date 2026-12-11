using System.Text.RegularExpressions;
using Floruna.SharedKernel;

namespace Floruna.Domain.I18n;

/// <summary>Idiomas suportados (mesma lista do Nest). Idioma e região são eixos separados: moeda e fuso vêm da loja.</summary>
public static class SupportedLocales
{
    public const string Default = "pt-BR";

    public static readonly IReadOnlyList<string> All = ["pt-BR", "en-US", "es-419"];

    public static bool IsSupported(string? value) => value is not null && All.Contains(value, StringComparer.Ordinal);
}

public static class I18nErrors
{
    public static Error UnsupportedLocale(string? locale) => Error.Validation("I18N_UNSUPPORTED_LOCALE", $"Idioma não suportado: {locale}.");

    public static readonly Error UnknownKey = Error.Validation("I18N_UNKNOWN_KEY", "Chave vazia.");

    public static Error ValueTooLong => Error.Validation("I18N_VALUE_TOO_LONG", $"Mensagem longa demais (máximo {TranslationOverride.MaxValue}).");

    public static Error HtmlNotAllowed => Error.Validation("I18N_HTML_NOT_ALLOWED", "Não use HTML com atributos na tradução.");

    public static Error TagNotSupported(string tag) => Error.Validation("I18N_TAG_NOT_SUPPORTED", $"Mensagens da API só aceitam <b> (encontrado <{tag}>).");

    public static Error InvalidIcu(string detail) => Error.Validation("I18N_INVALID_ICU", $"A mensagem tem chaves desbalanceadas: {detail}.");
}

/// <summary>
/// Mensagem editada pelo superadmin, sobrepondo o baseline em arquivo. É da PLATAFORMA, não de uma loja (sem
/// <c>ITenantOwned</c>, de propósito): escopar por loja criaria um catálogo divergente por loja.
/// </summary>
public sealed partial class TranslationOverride : Entity<Guid>
{
    public const int MaxKey = 200;
    public const int MaxValue = 2_000;
    public const int MaxHash = 64;

    /// <summary>Chaves da API (e-mail) dividem a tabela com as do front e ficam sob este prefixo.</summary>
    public const string ApiPrefix = "api.";

    private TranslationOverride()
        : base(Guid.Empty)
    {
        Locale = Key = Value = BaselineHash = string.Empty;
    }

    private TranslationOverride(string locale, string key, string value, string baselineHash, Guid updatedBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        Locale = locale;
        Key = key;
        Value = value;
        BaselineHash = baselineHash;
        UpdatedBy = updatedBy;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public string Locale { get; private set; }

    public string Key { get; private set; }

    public string Value { get; private set; }

    /// <summary>Hash do baseline na hora da tradução (calculado pelo BFF): quando deixa de bater, a tradução envelheceu.</summary>
    public string BaselineHash { get; private set; }

    public Guid UpdatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<TranslationOverride> Create(string locale, string key, string value, string baselineHash, Guid updatedBy, DateTimeOffset now)
    {
        var check = Validate(locale, key, value);
        return check.IsFailure ? check.Error : new TranslationOverride(locale, key, value, baselineHash, updatedBy, now);
    }

    /// <summary>
    /// O que a API sabe validar sozinha (as regras que dependem do baseline rodam no BFF): idioma, tamanho, HTML com
    /// atributos, tags fora de <c>&lt;b&gt;</c> nas chaves da API e ICU balanceado.
    /// </summary>
    public static Result Validate(string locale, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        if (!SupportedLocales.IsSupported(locale))
        {
            return I18nErrors.UnsupportedLocale(locale);
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return I18nErrors.UnknownKey;
        }

        if (value.Length > MaxValue)
        {
            return I18nErrors.ValueTooLong;
        }

        if (HtmlWithAttributes().IsMatch(value))
        {
            return I18nErrors.HtmlNotAllowed;
        }

        if (key.StartsWith(ApiPrefix, StringComparison.Ordinal))
        {
            foreach (Match tag in AnyTag().Matches(value))
            {
                if (tag.Groups[1].Value != "b")
                {
                    return I18nErrors.TagNotSupported(tag.Groups[1].Value);
                }
            }
        }

        var balanced = CheckBraces(value);
        return balanced is null ? Result.Success() : I18nErrors.InvalidIcu(balanced);
    }

    /// <summary>Chaves do ICU em profundidade 1 precisam abrir e fechar. Devolve o problema, ou null se estiver balanceado.</summary>
    internal static string? CheckBraces(string message)
    {
        var depth = 0;
        foreach (var c in message)
        {
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && --depth < 0)
            {
                return "chave \"}\" sem abertura";
            }
        }

        return depth == 0 ? null : "chave \"{\" não fechada";
    }

    public void Update(string value, string baselineHash, Guid updatedBy, DateTimeOffset now)
    {
        Value = value;
        BaselineHash = baselineHash;
        UpdatedBy = updatedBy;
        UpdatedAt = now;
    }

    [GeneratedRegex(@"<[a-zA-Z][a-zA-Z0-9-]*\s+[^>]*>")]
    private static partial Regex HtmlWithAttributes();

    [GeneratedRegex(@"<([a-zA-Z][a-zA-Z0-9-]*)[^>]*>")]
    private static partial Regex AnyTag();
}
