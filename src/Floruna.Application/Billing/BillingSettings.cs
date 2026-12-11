using Floruna.Domain.Platform;

namespace Floruna.Application.Billing;

/// <summary>Preços e credencial da assinatura do SaaS (conta de pagamento da PLATAFORMA, não a das lojas).</summary>
public sealed class BillingSettings
{
    public const string SectionName = "Billing";

    public long EssentialPlanPriceCents { get; set; } = 7_900;

    public long ProPlanPriceCents { get; set; } = 14_900;

    public long CompletePlanPriceCents { get; set; } = 24_900;

    /// <summary>Access token do Mercado Pago da plataforma. Vazio = assinaturas indisponíveis.</summary>
    public string PlatformAccessToken { get; set; } = string.Empty;

    /// <summary>URL do front, para a volta do checkout da assinatura.</summary>
    public string FrontendUrl { get; set; } = string.Empty;

    public long PriceOf(TenantPlan plan) => plan switch
    {
        TenantPlan.Essential => EssentialPlanPriceCents,
        TenantPlan.Pro => ProPlanPriceCents,
        TenantPlan.Complete => CompletePlanPriceCents,
        _ => 0,
    };

    public IReadOnlyDictionary<TenantPlan, long> Prices() =>
        Enum.GetValues<TenantPlan>().ToDictionary(p => p, PriceOf);
}
