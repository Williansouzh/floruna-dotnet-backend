using Floruna.SharedKernel;

namespace Floruna.Domain.Storefront;

/// <summary>Ocasião da compra, confirmada por quem recebeu (contrato do Nest: valores e rótulos).</summary>
public static class ReviewOccasions
{
    public static readonly IReadOnlyList<(string Value, string Label)> All =
    [
        ("aniversario", "Aniversário"), ("namoro", "Namoro"), ("casamento", "Casamento"), ("maes", "Dia das Mães"),
        ("nascimento", "Nascimento"), ("formatura", "Formatura"), ("agradecimento", "Agradecimento"), ("luto", "Homenagem"),
        ("corporativo", "Corporativo"), ("outra", "Outra ocasião"),
    ];

    public static bool IsValid(string? value) => All.Any(o => o.Value == value);
}

/// <summary>
/// Avaliação de compra verificada. Nasce pendente; a loja aprova, responde, fixa ou rejeita (apaga).
/// Única por (pedido, produto): a barreira contra reenviar o mesmo texto.
/// </summary>
public sealed class Review : Entity<Guid>, ITenantOwned
{
    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Avaliação não encontrada.");
    public static readonly Error Duplicate = Error.Conflict("CONFLICT", "Você já avaliou este produto neste pedido.");

    private Review()
        : base(Guid.Empty)
    {
        CustomerName = CustomerEmail = Text = Occasion = AdminReply = string.Empty;
    }

    public Review(
        TenantId tenantId, Guid productId, Guid? orderId, string customerName, string customerEmail, int rating, string text,
        string? photoUrl, string occasion, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        ProductId = productId;
        OrderId = orderId;
        CustomerName = customerName;
        CustomerEmail = customerEmail.Trim().ToLowerInvariant();
        Rating = rating;
        Text = text;
        PhotoUrl = photoUrl;
        Occasion = occasion;
        AdminReply = string.Empty;
        CreatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public Guid ProductId { get; private set; }

    /// <summary>Nulo só nas avaliações anteriores ao programa de fidelidade (migradas do Nest).</summary>
    public Guid? OrderId { get; private set; }

    public string CustomerName { get; private set; }

    /// <summary>Nunca exibido na vitrine.</summary>
    public string CustomerEmail { get; private set; }

    public int Rating { get; private set; }

    public string Text { get; private set; }

    public string? PhotoUrl { get; private set; }

    public string Occasion { get; private set; }

    public bool IsApproved { get; private set; }

    public string AdminReply { get; private set; }

    public bool IsPinned { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Pontos de fidelidade creditados na aprovação (0 = nenhum).</summary>
    public int PointsAwarded { get; private set; }

    /// <summary>Idempotente: reaprovar não muda nada. Devolve true só na PRIMEIRA aprovação (gatilho dos pontos).</summary>
    public bool Approve()
    {
        if (IsApproved)
        {
            return false;
        }

        IsApproved = true;
        return true;
    }

    public void RecordPoints(int points) => PointsAwarded = Math.Max(0, points);

    public void Reply(string text) => AdminReply = text;

    public void Pin(bool pinned) => IsPinned = pinned;
}

/// <summary>Resumo agregado das avaliações aprovadas (média com 1 casa, como no Nest).</summary>
public static class ReviewStats
{
    public static decimal Average(long sum, int count) => count == 0 ? 0 : Math.Round((decimal)sum / count, 1, MidpointRounding.AwayFromZero);
}
