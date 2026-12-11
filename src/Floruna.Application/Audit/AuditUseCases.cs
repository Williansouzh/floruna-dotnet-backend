using Floruna.Application.Messaging;
using Floruna.SharedKernel;

namespace Floruna.Application.Audit;

/// <summary>Item da trilha no formato do Nest. <c>actorEmail</c> é o e-mail ATUAL de quem agiu (o .NET não guarda o instantâneo).</summary>
public sealed record AuditLogItem(
    string Id, string Action, string? ActorId, string ActorEmail, string ActorRole, string Entity, string EntityId, string Summary,
    IReadOnlyList<string> ChangedFields, string Ip, string? ImpersonatedBy, string CreatedAt);

public sealed record AuditPage(IReadOnlyList<AuditLogItem> Items, int Total, int Pages);

public interface IAuditQueries
{
    /// <summary>Eventos da loja atual, do mais recente para o mais antigo.</summary>
    Task<(IReadOnlyList<AuditLogItem> Items, int Total)> ListAsync(int page, int limit, string? action, CancellationToken cancellationToken);
}

public sealed record ListAuditQuery(int Page, int Limit, string? Action) : IQuery<AuditPage>;

internal sealed class ListAuditHandler(IAuditQueries queries) : IQueryHandler<ListAuditQuery, AuditPage>
{
    public async Task<Result<AuditPage>> Handle(ListAuditQuery request, CancellationToken cancellationToken)
    {
        // Como no Nest: página mínima 1, limite até 100 (padrão 50).
        var page = Math.Max(1, request.Page);
        var limit = request.Limit is > 0 and <= 100 ? request.Limit : request.Limit > 100 ? 100 : 50;
        var (items, total) = await queries.ListAsync(page, limit, string.IsNullOrEmpty(request.Action) ? null : request.Action, cancellationToken);
        return new AuditPage(items, total, (int)Math.Ceiling((double)total / limit));
    }
}
