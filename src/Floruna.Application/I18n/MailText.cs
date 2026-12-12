using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Domain.I18n;
using Floruna.Domain.Platform;

namespace Floruna.Application.I18n;

/// <summary>Tradutor de um e-mail: idioma de QUEM LÊ, moeda e nome DA LOJA (eixos separados, como no Nest).</summary>
public sealed class MailText
{
    private readonly IReadOnlyDictionary<string, string> _override;
    private readonly IReadOnlyDictionary<string, string> _baseline;
    private readonly IReadOnlyDictionary<string, string> _defaultOverride;
    private readonly IReadOnlyDictionary<string, string> _defaultBaseline;

    internal MailText(
        string locale, string storeName, string currency,
        IReadOnlyDictionary<string, string> overrides, IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> defaultOverrides, IReadOnlyDictionary<string, string> defaultBaseline)
    {
        Locale = locale;
        StoreName = storeName;
        Currency = currency;
        _override = overrides;
        _baseline = baseline;
        _defaultOverride = defaultOverrides;
        _defaultBaseline = defaultBaseline;
    }

    public string Locale { get; }

    public string StoreName { get; }

    public string Currency { get; }

    /// <summary>Publicada pelo painel ganha do arquivo; o arquivo do idioma ganha do padrão; sem nada, a própria chave (nunca lança).</summary>
    public string T(string key, IReadOnlyDictionary<string, object?>? args = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var message = Find(key);
        return message is null ? key : IcuMessage.Format(Locale, message, args);
    }

    public string T(string key, params (string Name, object? Value)[] args) =>
        T(key, args.Length == 0 ? null : args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));

    /// <summary>Valor em centavos na moeda DA LOJA, formatado para o idioma de quem lê.</summary>
    public string Money(long cents)
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(Locale).Clone();
        culture.NumberFormat.CurrencySymbol = Currency switch { "BRL" => "R$", "USD" => "US$", "EUR" => "€", _ => Currency };
        return (cents / 100m).ToString("C2", culture);
    }

    private string? Find(string key)
    {
        var prefixed = TranslationOverride.ApiPrefix + key;
        return _override.GetValueOrDefault(prefixed)
            ?? _baseline.GetValueOrDefault(key)
            ?? _defaultOverride.GetValueOrDefault(prefixed)
            ?? _defaultBaseline.GetValueOrDefault(key);
    }
}

/// <summary>Monta o <see cref="MailText"/> de um destinatário.</summary>
public interface IMailTextFactory
{
    /// <summary>Idioma do destinatário se for suportado; senão o padrão da loja; senão pt-BR. Nunca o do request.</summary>
    Task<MailText> CreateAsync(string? recipientLocale, CancellationToken cancellationToken);
}

internal sealed class MailTextFactory(ITranslationStore translations, IApiMessageCatalog catalog, ITenantContext tenantContext, ITenantRepository tenants) : IMailTextFactory
{
    public async Task<MailText> CreateAsync(string? recipientLocale, CancellationToken cancellationToken)
    {
        var tenant = tenantContext.Tenant is { } current ? await tenants.GetByIdAsync(current.Id, cancellationToken) : null;
        var locale = SupportedLocales.IsSupported(recipientLocale) ? recipientLocale!
            : SupportedLocales.IsSupported(tenant?.Locale) ? tenant!.Locale
            : SupportedLocales.Default;
        var defaults = SupportedLocales.Default;
        return new MailText(
            locale,
            tenant?.Name ?? "Sua floricultura",
            tenant?.Currency ?? "BRL",
            await translations.MessagesAsync(locale, cancellationToken),
            catalog.Baseline(locale),
            locale == defaults ? new Dictionary<string, string>() : await translations.MessagesAsync(defaults, cancellationToken),
            locale == defaults ? new Dictionary<string, string>() : catalog.Baseline(defaults));
    }
}
