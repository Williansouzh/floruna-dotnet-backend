using Floruna.Domain.Compositions;
using Floruna.Domain.Ordering;
using Floruna.Domain.Production;

namespace Floruna.Application.Ordering;

/// <summary>Receita publicada congelada para um item do pedido (a versão vigente NO MOMENTO da compra).</summary>
public sealed record OrderItemComposition(int ItemIndex, Guid VersionId, int Version, IReadOnlyList<AssemblyJobLine> Lines);

/// <summary>
/// Resolve, para cada item do pedido, a receita publicada da variação (quando ela é feita por composição).
/// A variação só passa a ser "por composição" quando a receita é publicada e volta a produto pronto quando é arquivada
/// (módulo de composições): receita ativa e publicada é a mesma coisa que a política <c>composition</c> do Nest.
/// </summary>
public sealed class OrderCompositionResolver(ICompositionRepository compositions)
{
    public async Task<IReadOnlyList<OrderItemComposition>> ResolveAsync(IReadOnlyList<OrderItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var resolved = new List<OrderItemComposition>();
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].VariantId is not { } variantId ||
                await compositions.GetTemplateByVariantAsync(variantId, cancellationToken) is not { IsActive: true, PublishedVersionId: { } versionId })
            {
                continue;
            }

            if (await compositions.GetVersionAsync(versionId, cancellationToken) is not { State: CompositionVersionStates.Published } version)
            {
                continue;
            }

            resolved.Add(new OrderItemComposition(index, version.Id, version.Version,
                [.. version.Lines.Select(l => new AssemblyJobLine(l.InventoryItemId.ToString(), l.Quantity, l.Unit, l.ExpectedWastePercent, l.Required, l.FlexibleGroup))]));
        }

        return resolved;
    }
}
