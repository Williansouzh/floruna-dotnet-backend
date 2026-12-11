using System.Text.RegularExpressions;
using Floruna.SharedKernel;

namespace Floruna.Domain.Communications;

/// <summary>Chaves dos textos de comunicação (contrato com o front; as mesmas de <c>MESSAGE_TEMPLATE_KEYS</c> do Nest).</summary>
public static class NotificationTemplateKeys
{
    public const string OrderConfirmation = "orderConfirmation";
    public const string DeliveryUpdate = "deliveryUpdate";
    public const string OccasionReminder = "occasionReminder";
    public const string AbandonedCart = "abandonedCart";

    public static readonly IReadOnlyList<string> All = [OrderConfirmation, DeliveryUpdate, OccasionReminder, AbandonedCart];

    /// <summary>Variáveis aceitas por chave: texto com placeholder fora da lista é recusado na publicação.</summary>
    public static IReadOnlyList<string> PlaceholdersOf(string key) => key switch
    {
        OrderConfirmation => ["storeName", "customerName", "orderId", "total"],
        DeliveryUpdate => ["storeName", "customerName", "orderId", "statusLabel"],
        OccasionReminder => ["storeName", "customerName", "occasion"],
        AbandonedCart => ["storeName", "customerName"],
        _ => [],
    };

    /// <summary>Texto padrão da plataforma: vira a versão 1 de quem nunca escreveu o seu.</summary>
    public static (string Subject, string Body) DefaultOf(string key) => key switch
    {
        OrderConfirmation => ("Pedido recebido — {{storeName}}", "Olá, {{customerName}}. Recebemos seu pedido e em breve entraremos em contato."),
        DeliveryUpdate => ("Atualização do seu pedido — {{storeName}}", "Olá, {{customerName}}. Seu pedido agora está: {{statusLabel}}."),
        OccasionReminder => ("Uma data especial se aproxima — {{storeName}}", "Olá, {{customerName}}. {{occasion}} está chegando — podemos preparar algo especial."),
        AbandonedCart => ("Seu carrinho continua aqui — {{storeName}}", "Olá, {{customerName}}. Guardamos as flores que você separou."),
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };
}

public static class TemplateSources
{
    public const string Default = "default";
    public const string Store = "store";
}

public sealed record RenderedMessage(string Subject, string Body);

/// <summary>
/// Texto de comunicação versionado. Uma versão publicada nunca muda: mudar o texto cria a versão seguinte, e a notificação
/// já enviada continua apontando para o que o cliente de fato recebeu.
/// </summary>
public sealed partial class NotificationTemplate : Entity<Guid>, ITenantOwned
{
    public const int MaxSubject = 150;
    public const int MaxBody = 500;

    private NotificationTemplate()
        : base(Guid.Empty)
    {
        Key = Subject = Body = string.Empty;
        Source = TemplateSources.Default;
    }

    private NotificationTemplate(TenantId tenantId, string key, int version, string subject, string body, string source, Guid? publishedBy, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        Key = key;
        Version = version;
        Subject = subject;
        Body = body;
        Source = source;
        Active = true;
        PublishedBy = publishedBy;
        PublishedAt = now;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string Key { get; private set; }

    public int Version { get; private set; }

    public string Subject { get; private set; }

    public string Body { get; private set; }

    public string Source { get; private set; }

    public bool Active { get; private set; }

    public Guid? PublishedBy { get; private set; }

    public DateTimeOffset PublishedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Versão 1, com o texto padrão da plataforma.</summary>
    public static NotificationTemplate CreateDefault(TenantId tenantId, string key, DateTimeOffset now)
    {
        var (subject, body) = NotificationTemplateKeys.DefaultOf(key);
        return new(tenantId, key, 1, subject, body, TemplateSources.Default, null, now);
    }

    /// <summary>Próxima versão, escrita pela loja. Recusa chave desconhecida e variável fora da lista da chave.</summary>
    public Result<NotificationTemplate> PublishNext(string subject, string body, Guid? publishedBy, DateTimeOffset now)
    {
        var check = Validate(Key, subject, body);
        if (check.IsFailure)
        {
            return check.Error;
        }

        return new NotificationTemplate(TenantId, Key, Version + 1, subject, body, TemplateSources.Store, publishedBy, now);
    }

    /// <summary>A anterior continua legível, só deixa de ser a vigente.</summary>
    public void Deactivate(DateTimeOffset now)
    {
        Active = false;
        UpdatedAt = now;
    }

    public static Result Validate(string key, string subject, string body)
    {
        if (!NotificationTemplateKeys.All.Contains(key))
        {
            return Error.Validation("VALIDATION_ERROR", "key deve ser um de: " + string.Join(", ", NotificationTemplateKeys.All));
        }

        var allowed = NotificationTemplateKeys.PlaceholdersOf(key);
        var unknown = PlaceholdersIn(subject).Concat(PlaceholdersIn(body)).Distinct(StringComparer.Ordinal).Where(n => !allowed.Contains(n)).ToList();
        return unknown.Count == 0
            ? Result.Success()
            : Error.Validation(
                "VALIDATION_ERROR",
                $"Variável não disponível para \"{key}\": {string.Join(", ", unknown)}. Use {string.Join(", ", allowed.Select(n => "{{" + n + "}}"))}.");
    }

    /// <summary>Substitui as variáveis; o que não foi informado vira vazio (nunca deixa <c>{{customerName}}</c> chegar ao comprador).</summary>
    public static RenderedMessage Render(string subject, string body, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        string Replace(string text) => Placeholder().Replace(text, m => variables.TryGetValue(m.Groups[1].Value, out var v) ? v : string.Empty);
        var renderedSubject = Replace(subject).Trim();
        return new(renderedSubject.Length > 200 ? renderedSubject[..200] : renderedSubject, Replace(body).Trim());
    }

    private static IEnumerable<string> PlaceholdersIn(string text) => Placeholder().Matches(text).Select(m => m.Groups[1].Value);

    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_]+)\s*\}\}")]
    private static partial Regex Placeholder();
}
