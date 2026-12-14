using Floruna.SharedKernel;

namespace Floruna.Domain.Shipping;

/// <summary>
/// Embalagem de um envio: peso em gramas e medidas em centímetros (inteiros, para a conta de frete não
/// carregar arredondamento). Serve para o produto e para a embalagem padrão da loja.
/// </summary>
/// <remarks>Os limites são os do menor denominador entre as transportadoras do Melhor Envio (Correios).</remarks>
public sealed record ShippingPackage(int? WeightGrams, int? HeightCm, int? WidthCm, int? LengthCm)
{
    public const int MaxWeightGrams = 30_000;
    public const int MaxSideCm = 105;

    public static readonly ShippingPackage Empty = new(null, null, null, null);

    /// <summary>Nada informado: a cotação cai na embalagem padrão da loja.</summary>
    public bool IsEmpty => WeightGrams is null && HeightCm is null && WidthCm is null && LengthCm is null;

    /// <summary>Peso e as três medidas informados: só então dá para cotar sem fallback.</summary>
    public bool IsComplete => WeightGrams is > 0 && HeightCm is > 0 && WidthCm is > 0 && LengthCm is > 0;

    /// <summary>Volume em cm³ (0 se incompleta).</summary>
    public long VolumeCm3 => IsComplete ? (long)HeightCm!.Value * WidthCm!.Value * LengthCm!.Value : 0;

    public static readonly Error Partial = Error.Validation(
        "VALIDATION_ERROR", "Informe peso, altura, largura e comprimento juntos, ou deixe todos em branco.", ["Informe peso, altura, largura e comprimento juntos, ou deixe todos em branco."]);

    public static readonly Error OutOfRange = Error.Validation(
        "VALIDATION_ERROR",
        $"Peso de 1 g a {MaxWeightGrams} g e medidas de 1 a {MaxSideCm} cm.",
        [$"Peso de 1 g a {MaxWeightGrams} g e medidas de 1 a {MaxSideCm} cm."]);

    /// <summary>Vazia é válida (opcional). Preenchida precisa estar completa e dentro dos limites.</summary>
    public Result Validate()
    {
        if (IsEmpty)
        {
            return Result.Success();
        }

        if (WeightGrams is null || HeightCm is null || WidthCm is null || LengthCm is null)
        {
            return Partial;
        }

        var inRange = WeightGrams is >= 1 and <= MaxWeightGrams
            && HeightCm is >= 1 and <= MaxSideCm
            && WidthCm is >= 1 and <= MaxSideCm
            && LengthCm is >= 1 and <= MaxSideCm;
        return inRange ? Result.Success() : OutOfRange;
    }
}
