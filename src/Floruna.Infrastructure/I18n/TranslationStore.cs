using System.Reflection;
using System.Text.Json;
using Floruna.Application.I18n;
using Floruna.Domain.I18n;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Floruna.Infrastructure.I18n;

/// <summary>
/// Traduções da plataforma. A leitura pública fica no caminho de render de toda página, então tem cache curto por
/// réplica (sem Redis): quem grava invalida a própria réplica na hora; as outras convergem pelo TTL.
/// </summary>
internal sealed class TranslationStore(FlorunaDbContext db, IMemoryCache cache) : ITranslationStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyDictionary<string, string>> MessagesAsync(string locale, CancellationToken cancellationToken) =>
        (await cache.GetOrCreateAsync(CacheKey(locale), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            var rows = await db.TranslationOverrides.AsNoTracking().Where(o => o.Locale == locale).Select(o => new { o.Key, o.Value }).ToListAsync(cancellationToken);
            return (IReadOnlyDictionary<string, string>)rows.ToDictionary(r => r.Key, r => r.Value);
        }))!;

    public async Task<IReadOnlyList<TranslationOverride>> ListAsync(string locale, CancellationToken cancellationToken) =>
        await db.TranslationOverrides.AsNoTracking().Where(o => o.Locale == locale).OrderBy(o => o.Key).ToListAsync(cancellationToken);

    public async Task UpsertAsync(TranslationOverride value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO translation_overrides (id, locale, key, value, baseline_hash, updated_by, created_at, updated_at)
            VALUES ({value.Id}, {value.Locale}, {value.Key}, {value.Value}, {value.BaselineHash}, {value.UpdatedBy}, {value.CreatedAt}, {value.UpdatedAt})
            ON CONFLICT (locale, key) DO UPDATE
            SET value = EXCLUDED.value, baseline_hash = EXCLUDED.baseline_hash, updated_by = EXCLUDED.updated_by, updated_at = EXCLUDED.updated_at
            """,
            cancellationToken);
        cache.Remove(CacheKey(value.Locale));
    }

    public async Task RemoveAsync(string locale, string key, CancellationToken cancellationToken)
    {
        await db.TranslationOverrides.Where(o => o.Locale == locale && o.Key == key).ExecuteDeleteAsync(cancellationToken);
        cache.Remove(CacheKey(locale));
    }

    private static string CacheKey(string locale) => $"i18n:overrides:{locale}";
}

/// <summary>Os catálogos JSON do Nest (<c>messages/&lt;locale&gt;/mail.json</c>), achatados em <c>a.b.c</c>, embutidos no assembly.</summary>
internal sealed class ApiMessageCatalog : IApiMessageCatalog
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _catalogs = Load();

    public IReadOnlyDictionary<string, string> Baseline(string locale) =>
        _catalogs.TryGetValue(locale, out var catalog) ? catalog : new Dictionary<string, string>();

    private static Dictionary<string, IReadOnlyDictionary<string, string>> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var locale in SupportedLocales.All)
        {
            var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Contains($".{locale.Replace("-", "_", StringComparison.Ordinal)}.", StringComparison.Ordinal) && n.EndsWith("mail.json", StringComparison.Ordinal));
            var flat = new Dictionary<string, string>(StringComparer.Ordinal);
            if (name is not null)
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var doc = JsonDocument.Parse(stream);
                Flatten(doc.RootElement, string.Empty, flat);
            }

            result[locale] = flat;
        }

        return result;
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                into[prefix] = element.GetString()!;
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Flatten(property.Value, prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}", into);
                }

                break;
        }
    }
}
