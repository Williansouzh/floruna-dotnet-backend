using Floruna.SharedKernel;

namespace Floruna.Domain.Shipping;

/// <summary>Uma linha do carrinho para o frete: a embalagem do produto (null = sem medidas) e a quantidade.</summary>
public sealed record ShippingLine(ShippingPackage? Package, int Quantity);

/// <summary>
/// Junta o carrinho inteiro numa ÚNICA embalagem para cotar uma vez só (sem cobrar frete por item).
/// Regra: o peso soma; as unidades se empilham (altura soma), com a maior largura e o maior comprimento.
/// Se a pilha passa do limite de altura, a base cresce para o volume total caber (o volume nunca diminui).
/// </summary>
public static class PackageConsolidator
{
    public static readonly Error MissingMeasures = Error.Validation(
        "SHIPPING_MISSING_MEASURES",
        "Há produto sem medidas e a loja não definiu a embalagem padrão.",
        ["Há produto sem medidas e a loja não definiu a embalagem padrão."]);

    public static readonly Error TooBig = Error.Validation(
        "SHIPPING_PACKAGE_TOO_BIG", "O pedido não cabe numa única embalagem de envio.", ["O pedido não cabe numa única embalagem de envio."]);

    /// <param name="lines">Itens do carrinho.</param>
    /// <param name="fallback">Embalagem padrão da loja, usada para o produto sem medidas.</param>
    public static Result<ShippingPackage> Consolidate(IReadOnlyCollection<ShippingLine> lines, ShippingPackage fallback)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(fallback);

        long weight = 0;
        long stackedHeight = 0;
        long volume = 0;
        var maxWidth = 0;
        var maxLength = 0;

        foreach (var line in lines)
        {
            var package = line.Package is { IsComplete: true } own ? own : fallback;
            if (!package.IsComplete)
            {
                return MissingMeasures;
            }

            weight += (long)package.WeightGrams!.Value * line.Quantity;
            stackedHeight += (long)package.HeightCm!.Value * line.Quantity;
            volume += package.VolumeCm3 * line.Quantity;
            maxWidth = Math.Max(maxWidth, package.WidthCm!.Value);
            maxLength = Math.Max(maxLength, package.LengthCm!.Value);
        }

        if (weight == 0 || weight > ShippingPackage.MaxWeightGrams)
        {
            return weight == 0 ? MissingMeasures : TooBig;
        }

        var height = stackedHeight;
        var width = (long)maxWidth;
        var length = (long)maxLength;
        if (height > ShippingPackage.MaxSideCm)
        {
            height = ShippingPackage.MaxSideCm;
            var baseArea = (volume + height - 1) / height; // teto: o volume nunca diminui
            length = Math.Max(length, (baseArea + width - 1) / width);
            if (length > ShippingPackage.MaxSideCm)
            {
                width = Math.Max(width, (baseArea + ShippingPackage.MaxSideCm - 1) / ShippingPackage.MaxSideCm);
                length = Math.Max(maxLength, (baseArea + width - 1) / width);
            }

            if (width > ShippingPackage.MaxSideCm || length > ShippingPackage.MaxSideCm)
            {
                return TooBig;
            }
        }

        return new ShippingPackage((int)weight, (int)height, (int)width, (int)length);
    }
}
