using Floruna.SharedKernel;

namespace Floruna.Domain.Integrations;

/// <summary>
/// Fato publicado para parceiros (webhook) no MESMO nome e corpo do contrato do Nest (<c>catalog.*</c>, <c>inventory.*</c>...).
/// O agregado registra; a outbox grava na mesma transação; o despachante entrega às assinaturas interessadas. Os valores de
/// <see cref="Data"/> são simples (texto, número, booleano, nulo, listas deles), com chaves já em camelCase.
/// </summary>
public sealed record IntegrationEvent(string Type, TenantId TenantId, string AggregateId, IReadOnlyDictionary<string, object?> Data, DateTimeOffset OccurredAt)
    : DomainEvent(OccurredAt);
