using System.Globalization;
using Floruna.Domain.Platform;

namespace Floruna.Application.Tenants;

/// <summary>
/// Loja como o front a conhece (<c>toSafeTenant</c> do Nest).
/// </summary>
public sealed record TenantResponse(
    string Id,
    string Name,
    string Slug,
    string? CustomDomain,
    string CustomDomainStatus,
    string Status,
    string Plan,
    string EffectivePlan,
    bool InTrial,
    string? TrialEndsAt,
    string? PastDueSince,
    bool OnboardingCompleted,
    string? GoLiveAt,
    bool Live,
    TenantProfileResponse Profile,
    LocalesResponse Locales)
{
    public static TenantResponse From(Tenant tenant, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return new TenantResponse(
            tenant.Id.ToString(),
            tenant.Name,
            tenant.Slug.Value,
            tenant.CustomDomain,
            tenant.CustomDomainVerified ? "verified" : "pending",
            ToContract(tenant.Status),
            ToContract(tenant.Plan),
            ToContract(tenant.EffectivePlan(now)),
            tenant.InTrial(now),
            Iso(tenant.TrialEndsAt),
            Iso(tenant.PastDueSince),
            tenant.OnboardingCompleted,
            Iso(tenant.GoLiveAt),
            tenant.IsLive(now),
            new TenantProfileResponse(tenant.Profile.Personality, tenant.Profile.Occasions, tenant.Profile.Goal, tenant.Profile.Region),
            new LocalesResponse(tenant.Locale, tenant.SupportedLocales.Contains(tenant.Locale) ? tenant.SupportedLocales : [tenant.Locale, .. tenant.SupportedLocales]));
    }

    /// <summary>Enums viram as strings do contrato (<c>free</c>, <c>active</c>...).</summary>
    public static string ToContract(Enum value) =>
        value.ToString().ToLowerInvariant();

    internal static string? Iso(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

/// <summary>Idiomas da vitrine: o padrão e os oferecidos (o padrão sempre está na lista).</summary>
public sealed record LocalesResponse(string Default, IReadOnlyList<string> Supported);

public sealed record TenantProfileResponse(string? Personality, IReadOnlyList<string> Occasions, string? Goal, string Region);

/// <param name="LoginCode">Grant de uso único (2 min) do login automático: o site troca em <c>/auth/admin/app-pairing/exchange</c>
/// no endereço da loja. <c>null</c> = o site cai na tela de "entre no painel".</param>
public sealed record SignupResponse(TenantResponse Tenant, string? LoginCode);
