using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Platform;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;

namespace Floruna.Application.Tenants;

/// <summary>
/// Reconcilia o ESTADO da loja quando o plano diminui. Sem isto, um pago→grátis deixava a loja com recursos que o
/// plano não permite (mais produtos que o teto, gateway ativo, domínio próprio roteando).
/// Desativa (NÃO apaga) os produtos além do teto, desliga o gateway (volta ao Pix manual) e suspende o roteamento
/// do domínio próprio (reverificar ao voltar). Idempotente. Não salva: quem chama decide a transação.
/// </summary>
/// <remarks>Fiscal, integrações e WhatsApp também são desligados no Nest; esses módulos ainda não existem no .NET.</remarks>
internal sealed class PlanReconciler(TenantContext tenantContext, IPlatformQueries platform, IPaymentRepository payments, ICatalogCache catalogCache)
{
    public async Task ReconcileAsync(Tenant tenant, TenantPlan plan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var limits = PlanCatalog.For(plan);

        // Produtos e configuração de pagamento são da loja: abre o contexto dela.
        using (tenantContext.Enter(new ResolvedTenant(tenant.Id, tenant.Slug.Value, tenant.Status, plan, tenant.TimeZone)))
        {
            if (limits.MaxProducts is { } max && await platform.DeactivateExcessProductsAsync(max, cancellationToken) > 0)
            {
                await catalogCache.InvalidateAsync(cancellationToken);
            }

            if (!limits.Allows(PlanFeature.PaymentGateway) && await payments.GetSettingsAsync(cancellationToken) is { UseMercadoPago: true } settings)
            {
                settings.Update(false, settings.OfflineFallbackEnabled, settings.PixKey, settings.PixReceiverName, settings.PixCity);
            }
        }

        if (!limits.Allows(PlanFeature.CustomDomain) && tenant.CustomDomain is not null && tenant.CustomDomainVerified)
        {
            tenant.SuspendCustomDomainRouting();
        }
    }
}
