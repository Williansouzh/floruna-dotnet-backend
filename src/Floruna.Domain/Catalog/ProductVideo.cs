namespace Floruna.Domain.Catalog;

/// <summary>
/// Vídeo curto do produto (ADR-0005 do site): sempre acompanha um pôster (imagem) para a vitrine
/// não baixar o vídeo antes de ele aparecer. As fotos continuam em <see cref="Product.Images"/>.
/// </summary>
/// <param name="Url">Caminho do vídeo no storage da loja (<c>/uploads/&lt;loja&gt;/&lt;uuid&gt;.mp4</c>).</param>
/// <param name="PosterUrl">Imagem de capa.</param>
/// <param name="DurationMs">Duração em milissegundos (500 a 30 000). Inteiro: o domínio não usa ponto flutuante.</param>
public sealed record ProductVideo(string Url, string PosterUrl, int DurationMs)
{
    public const int MaxPerProduct = 3;
    public const int MinDurationMs = 500;
    public const int MaxDurationMs = 30_000;
}
