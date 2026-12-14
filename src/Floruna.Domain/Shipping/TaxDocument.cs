namespace Floruna.Domain.Shipping;

/// <summary>CPF/CNPJ: normaliza para dígitos e confere os dígitos verificadores. Reaproveitado pelo CPF do destinatário na etiqueta (Fase 2).</summary>
public static class TaxDocument
{
    /// <summary>Só os dígitos ("123.456.789-09" → "12345678909").</summary>
    public static string Digits(string? value) => new([.. (value ?? string.Empty).Where(char.IsAsciiDigit)]);

    public static bool IsValidCpf(string? value)
    {
        var d = Digits(value);
        return d.Length == 11 && !AllSame(d) && Check(d, 9, 10) && Check(d, 10, 11);
    }

    public static bool IsValidCnpj(string? value)
    {
        var d = Digits(value);
        return d.Length == 14 && !AllSame(d) && CheckCnpj(d, 12) && CheckCnpj(d, 13);
    }

    public static bool IsValid(string? value) => IsValidCpf(value) || IsValidCnpj(value);

    private static bool AllSame(string d) => d.All(c => c == d[0]);

    private static bool Check(string d, int length, int weightStart)
    {
        var sum = 0;
        for (var i = 0; i < length; i++)
        {
            sum += (d[i] - '0') * (weightStart - i);
        }

        var digit = sum * 10 % 11 % 10;
        return d[length] - '0' == digit;
    }

    private static bool CheckCnpj(string d, int length)
    {
        int[] weights = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        var sum = 0;
        for (var i = 0; i < length; i++)
        {
            sum += (d[i] - '0') * weights[weights.Length - length + i];
        }

        var rest = sum % 11;
        var digit = rest < 2 ? 0 : 11 - rest;
        return d[length] - '0' == digit;
    }
}
