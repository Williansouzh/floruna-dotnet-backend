using Floruna.SharedKernel;

namespace Floruna.Domain.Ordering;

/// <summary>Estado de uma rodada de aprovação. Contrato: <c>awaiting, approved, changes_requested, expired, released, replaced</c>.</summary>
public enum BouquetPreviewState
{
    Awaiting,
    Approved,
    ChangesRequested,
    Expired,
    Released,
    Replaced,
}

public static class BouquetPreviewContract
{
    public static string ToContract(BouquetPreviewState state) => state switch
    {
        BouquetPreviewState.ChangesRequested => "changes_requested",
        _ => state.ToString().ToLowerInvariant(),
    };
}

/// <summary>O recorte das configurações da loja que a regra precisa ler.</summary>
/// <param name="OnTimeout"><c>ship</c> (seguir assim mesmo) ou <c>hold</c> (segurar até a loja liberar).</param>
public sealed record BouquetApprovalPolicy(bool Enabled, int WindowMinutes, string OnTimeout)
{
    public const string Ship = "ship";

    public const string Hold = "hold";

    public static BouquetApprovalPolicy Disabled { get; } = new(false, 10, Ship);

    public static BouquetApprovalPolicy From(bool enabled, int windowMinutes, string? onTimeout) =>
        new(enabled, windowMinutes > 0 ? windowMinutes : 10, onTimeout == Hold ? Hold : Ship);
}

/// <summary>
/// Uma rodada de aprovação do buquê pronto: a loja fotografa o arranjo antes de despachar e o comprador aprova ou
/// pede ajuste. O prazo é curto de propósito (flor não espera); o que acontece no silêncio é regra da loja.
/// </summary>
public sealed class BouquetPreview
{
    private BouquetPreview()
    {
        PhotoUrl = StoreNote = CustomerComment = DecidedBy = SentBy = OnTimeout = string.Empty;
    }

    internal BouquetPreview(
        string photoUrl, string storeNote, DateTimeOffset sentAt, DateTimeOffset expiresAt, string onTimeout, string sentBy,
        BouquetPreviewState state = BouquetPreviewState.Awaiting, DateTimeOffset? decidedAt = null, string decidedBy = "")
    {
        Id = Guid.CreateVersion7();
        PhotoUrl = photoUrl;
        StoreNote = storeNote;
        State = state;
        SentAt = sentAt;
        ExpiresAt = expiresAt;
        OnTimeout = onTimeout;
        CustomerComment = string.Empty;
        DecidedAt = decidedAt;
        DecidedBy = decidedBy;
        SentBy = sentBy;
    }

    public Guid Id { get; private set; }

    public string PhotoUrl { get; private set; }

    /// <summary>Recado da florista junto da foto ("trocamos a fita por uma rosa").</summary>
    public string StoreNote { get; private set; }

    public BouquetPreviewState State { get; private set; }

    public DateTimeOffset SentAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>Regra de prazo vigente no envio, congelada na rodada.</summary>
    public string OnTimeout { get; private set; }

    public string CustomerComment { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary><c>customer</c>, <c>system</c> (prazo) ou o e-mail de quem liberou na loja.</summary>
    public string DecidedBy { get; private set; }

    public string SentBy { get; private set; }

    /// <summary>
    /// Estado que vale AGORA: uma rodada <c>awaiting</c> com prazo vencido já é <c>expired</c> para efeito de regra,
    /// mesmo antes de a varredura gravar isso (a loja não fica presa esperando o job para despachar).
    /// </summary>
    public BouquetPreviewState EffectiveState(DateTimeOffset now) =>
        State == BouquetPreviewState.Awaiting && ExpiresAt <= now ? BouquetPreviewState.Expired : State;

    /// <summary>A rodada libera o despacho?</summary>
    public bool ClearsDispatch(DateTimeOffset now) => EffectiveState(now) switch
    {
        BouquetPreviewState.Approved or BouquetPreviewState.Released => true,
        BouquetPreviewState.Expired => OnTimeout == BouquetApprovalPolicy.Ship,
        _ => false,
    };

    internal bool Replace(DateTimeOffset now)
    {
        if (State != BouquetPreviewState.Awaiting)
        {
            return false;
        }

        Close(BouquetPreviewState.Replaced, "system", now);
        return true;
    }

    internal bool Answer(BouquetPreviewState state, string comment, DateTimeOffset now)
    {
        if (State != BouquetPreviewState.Awaiting || ExpiresAt <= now)
        {
            return false;
        }

        CustomerComment = comment;
        Close(state, "customer", now);
        return true;
    }

    internal bool Release(string by, DateTimeOffset now)
    {
        if (State is not (BouquetPreviewState.Awaiting or BouquetPreviewState.ChangesRequested or BouquetPreviewState.Expired))
        {
            return false;
        }

        Close(BouquetPreviewState.Released, by, now);
        return true;
    }

    internal bool Expire(DateTimeOffset now)
    {
        if (State != BouquetPreviewState.Awaiting || ExpiresAt > now)
        {
            return false;
        }

        Close(BouquetPreviewState.Expired, "system", now);
        return true;
    }

    private void Close(BouquetPreviewState state, string by, DateTimeOffset now)
    {
        State = state;
        DecidedAt = now;
        DecidedBy = by;
    }
}

/// <summary>Fato da aprovação do buquê (vai para a outbox). Uma rodada, um tipo de evento.</summary>
/// <param name="Kind"><c>sent, approved, changes_requested, expired, released</c>.</param>
public sealed record BouquetPreviewChanged(OrderId OrderId, TenantId TenantId, Guid PreviewId, string Kind, DateTimeOffset OccurredAt) : DomainEvent(OccurredAt);

public static class BouquetApprovalErrors
{
    public static readonly Error PosSale = Error.Conflict("CONFLICT", "Venda de balcão não passa por aprovação de foto.");
    public static readonly Error NotPreviewable = Error.Conflict("CONFLICT", "A foto do buquê só pode ser enviada com o pedido confirmado ou em preparo.");
    public static readonly Error NothingToApprove = Error.NotFound("NOT_FOUND", "Não há foto para aprovar neste pedido.");
    public static readonly Error Expired = Error.Conflict("CONFLICT", "O prazo para responder terminou. Se quiser mudar algo, fale com a loja.");
    public static readonly Error AlreadyAnswered = Error.Conflict("CONFLICT", "Esta foto já foi respondida.");
    public static readonly Error AlreadyReleased = Error.Conflict("CONFLICT", "O envio deste pedido já está liberado.");
    public static readonly Error CommentRequired = Error.Validation("VALIDATION_ERROR", "Conte para a loja o que você gostaria de mudar.");
}

public static class BouquetApprovalRules
{
    /// <summary>Saídas da loja que a aprovação segura.</summary>
    public static bool IsGatedTarget(OrderStatus target) => target is OrderStatus.EmEntrega or OrderStatus.Entregue;

    /// <summary>
    /// Motivo para recusar a transição, ou <c>null</c> se ela pode seguir. Só olha a SAÍDA da loja (em entrega/entregue)
    /// de um pedido online que ainda não saiu: venda de balcão é entregue na mão e cancelamento nunca é bloqueado.
    /// </summary>
    public static Error? DispatchBlocker(Order order, OrderStatus target, BouquetApprovalPolicy policy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.Enabled || order.Origin == "pdv" || !IsGatedTarget(target) || IsGatedTarget(order.Status))
        {
            return null;
        }

        if (order.CurrentBouquetPreview is not { } preview)
        {
            return Error.Conflict("CONFLICT", "Envie a foto do buquê pronto para o cliente aprovar antes de despachar.");
        }

        if (preview.ClearsDispatch(now))
        {
            return null;
        }

        return preview.EffectiveState(now) switch
        {
            BouquetPreviewState.Awaiting => Error.Conflict("CONFLICT",
                $"Aguardando o cliente aprovar a foto do buquê (até {Math.Max(1, (int)Math.Ceiling((preview.ExpiresAt - now).TotalMinutes))} min)."),
            BouquetPreviewState.ChangesRequested => Error.Conflict("CONFLICT", "O cliente pediu ajustes no buquê: envie uma nova foto ou libere o envio."),
            _ => Error.Conflict("CONFLICT", "O prazo de aprovação terminou sem resposta: libere o envio manualmente."),
        };
    }
}
