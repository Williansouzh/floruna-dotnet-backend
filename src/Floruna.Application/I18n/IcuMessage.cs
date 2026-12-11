using System.Globalization;
using System.Text;

namespace Floruna.Application.I18n;

/// <summary>
/// Formatador do subconjunto de ICU que as mensagens de e-mail usam: <c>{nome}</c>, <c>{n, plural, =0 {…} one {…} other {…}}</c> (com <c>#</c>)
/// e <c>{x, select, a {…} other {…}}</c>. A tag <c>&lt;b&gt;</c> vira texto simples (os e-mails do .NET são texto). Nunca lança: mensagem
/// quebrada volta crua, como no <c>translate()</c> do Nest, porque um e-mail com o texto errado é melhor que um pedido que não confirma.
/// </summary>
public static class IcuMessage
{
    public static string Format(string locale, string message, IReadOnlyDictionary<string, object?>? args)
    {
        ArgumentNullException.ThrowIfNull(message);
        try
        {
            var index = 0;
            var text = Parse(message, ref index, locale, args ?? new Dictionary<string, object?>(), null, inner: false);
            return text.Replace("<b>", string.Empty, StringComparison.Ordinal).Replace("</b>", string.Empty, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return message;
        }
    }

    private static string Parse(string s, ref int i, string locale, IReadOnlyDictionary<string, object?> args, decimal? pluralValue, bool inner)
    {
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '}')
            {
                if (!inner)
                {
                    throw new FormatException("chave sem abertura");
                }

                return sb.ToString();
            }

            if (c == '#' && pluralValue is { } n)
            {
                sb.Append(n.ToString("0.##", CultureInfo.GetCultureInfo(locale)));
                i++;
                continue;
            }

            if (c != '{')
            {
                sb.Append(c);
                i++;
                continue;
            }

            i++;
            sb.Append(Argument(s, ref i, locale, args));
        }

        if (inner)
        {
            throw new FormatException("chave sem fechamento");
        }

        return sb.ToString();
    }

    private static string Argument(string s, ref int i, string locale, IReadOnlyDictionary<string, object?> args)
    {
        var name = Until(s, ref i, ",}").Trim();
        if (i >= s.Length)
        {
            throw new FormatException("argumento sem fechamento");
        }

        if (s[i] == '}')
        {
            i++;
            return args.TryGetValue(name, out var value) ? Convert.ToString(value, CultureInfo.GetCultureInfo(locale)) ?? string.Empty : "{" + name + "}";
        }

        i++; // vírgula
        var kind = Until(s, ref i, ",}").Trim();
        if (i >= s.Length || s[i] != ',')
        {
            // "{n, number}" e afins: trata como argumento simples.
            if (i < s.Length)
            {
                i++;
            }

            return args.TryGetValue(name, out var simple) ? Convert.ToString(simple, CultureInfo.GetCultureInfo(locale)) ?? string.Empty : string.Empty;
        }

        i++; // vírgula
        var options = new List<(string Selector, int Start)>();
        var branches = new Dictionary<string, string>(StringComparer.Ordinal);
        while (true)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            if (i >= s.Length)
            {
                throw new FormatException("seleção sem fechamento");
            }

            if (s[i] == '}')
            {
                i++;
                break;
            }

            var selector = Until(s, ref i, "{").Trim();
            if (i >= s.Length)
            {
                throw new FormatException("ramo sem abertura");
            }

            i++; // {
            options.Add((selector, i));
            branches[selector] = string.Empty;
            // Pula o ramo sem formatar; o ramo escolhido é formatado depois, a partir do início guardado.
            var depth = 1;
            while (i < s.Length && depth > 0)
            {
                depth += s[i] == '{' ? 1 : s[i] == '}' ? -1 : 0;
                i++;
            }

            if (depth != 0)
            {
                throw new FormatException("ramo sem fechamento");
            }
        }

        var has = args.TryGetValue(name, out var raw);
        string chosen;
        decimal? plural = null;
        if (kind == "plural")
        {
            var number = has && raw is not null ? Convert.ToDecimal(raw, CultureInfo.InvariantCulture) : 0m;
            plural = number;
            chosen = options.Any(o => o.Selector == "=" + number.ToString("0.##", CultureInfo.InvariantCulture))
                ? "=" + number.ToString("0.##", CultureInfo.InvariantCulture)
                : PluralCategory(locale, number);
        }
        else if (kind == "select")
        {
            var key = has ? Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
            chosen = options.Any(o => o.Selector == key) ? key : "other";
        }
        else
        {
            throw new FormatException("tipo de argumento desconhecido");
        }

        var pick = options.FirstOrDefault(o => o.Selector == chosen);
        if (pick.Selector is null)
        {
            pick = options.FirstOrDefault(o => o.Selector == "other");
        }

        if (pick.Selector is null)
        {
            throw new FormatException("falta o ramo other");
        }

        var at = pick.Start;
        return Parse(s, ref at, locale, args, plural, inner: true);
    }

    /// <summary>Categorias que o catálogo usa: <c>one</c>/<c>other</c>. No português o zero e o um são "one"; em inglês e espanhol, só o um.</summary>
    private static string PluralCategory(string locale, decimal n) =>
        locale.StartsWith("pt", StringComparison.Ordinal) ? (n is >= 0 and < 2 ? "one" : "other") : (n == 1 ? "one" : "other");

    private static string Until(string s, ref int i, string stops)
    {
        var start = i;
        while (i < s.Length && !stops.Contains(s[i], StringComparison.Ordinal))
        {
            i++;
        }

        return s[start..i];
    }
}
