using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Floruna.Infrastructure.Fiscal;

/// <summary>
/// Código IBGE do município pelo nome e UF, exigido na NF-e. Tabela oficial (API de localidades do IBGE, 22/12/2026) embutida: sem ela,
/// cada nota dependeria de mais um serviço externo e mandaria o CEP do comprador para fora.
/// </summary>
internal static class IbgeCities
{
    private static readonly Lazy<FrozenDictionary<string, string>> Codes = new(Load);

    /// <summary>Ignora acento, caixa e pontuação ("Santa Bárbara d'Oeste" = "SANTA BARBARA D OESTE"). Null = não existe na UF.</summary>
    public static string? CodeOf(string city, string state) => Codes.Value.GetValueOrDefault(Key(city, state));

    private static FrozenDictionary<string, string> Load()
    {
        using var stream = typeof(IbgeCities).Assembly.GetManifestResourceStream("Floruna.Infrastructure.Fiscal.municipios-ibge.tsv")!;
        using var reader = new StreamReader(stream);
        var codes = new Dictionary<string, string>(6_000, StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var columns = line.Split('\t');
            codes.Add(Key(columns[2], columns[1]), columns[0]);
        }

        return codes.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string Key(string city, string state)
    {
        var key = new StringBuilder(state.Trim().ToUpperInvariant()).Append(':');
        foreach (var c in city.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                key.Append(char.ToUpper(c, CultureInfo.InvariantCulture));
            }
        }

        return key.ToString();
    }
}
