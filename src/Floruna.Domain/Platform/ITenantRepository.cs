using Floruna.SharedKernel;

namespace Floruna.Domain.Platform;

/// <summary>
/// Repository do agregado Tenant. A interface mora no DOMÍNIO (ela fala a
/// língua do negócio); a implementação com EF Core mora na Infrastructure.
/// Isso é Inversão de Dependência: o domínio define o contrato, o detalhe obedece.
/// </summary>
public interface ITenantRepository
{
    void Add(Tenant tenant);

    Task<Tenant?> GetByIdAsync(TenantId id, CancellationToken cancellationToken);

    /// <summary>Pela assinatura do gateway da plataforma (webhook de cobrança: não há loja no contexto).</summary>
    Task<Tenant?> GetBySubscriptionIdAsync(string subscriptionId, CancellationToken cancellationToken);

    /// <summary>Outra loja já tem este domínio VERIFICADO?</summary>
    Task<bool> IsDomainVerifiedByAnotherAsync(string domain, TenantId except, CancellationToken cancellationToken);

    /// <summary>Loja dona do código de indicação (maiúsculas; <c>null</c> se não existe).</summary>
    Task<TenantId?> FindIdByReferralCodeAsync(string referralCode, CancellationToken cancellationToken);
}
