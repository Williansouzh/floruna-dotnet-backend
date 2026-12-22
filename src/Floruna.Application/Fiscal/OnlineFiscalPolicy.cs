using Floruna.Application.Abstractions;
using Floruna.Domain.Platform;

namespace Floruna.Application.Fiscal;

/// <summary>
/// A loja emite NF-e do pedido online? Um lugar só para a resposta, porque três pontos dependem dela: a vitrine (pede o CPF/CNPJ), o
/// checkout (exige) e o pagamento confirmado (pede a nota). Sem nota a emitir, o documento do comprador nem é guardado (LGPD).
/// </summary>
internal sealed class OnlineFiscalPolicy(IFiscalRepository repository, IFiscalProvider provider, ITenantContext tenantContext)
{
    public async Task<bool> AppliesAsync(CancellationToken cancellationToken) =>
        provider.EmitsOnlineOrders &&
        PlanCatalog.For(tenantContext.Tenant?.EffectivePlan ?? TenantPlan.Free).Allows(PlanFeature.Fiscal) &&
        await repository.GetProfileAsync(cancellationToken) is { IsOperational: true };
}
