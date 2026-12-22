using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Application.Storefront;
using Floruna.Domain.Audit;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;
using Floruna.Domain.Settings;
using Floruna.Domain.Storefront;
using Floruna.SharedKernel;

namespace Floruna.Application.Settings;

/// <summary>Corpo de <c>GET /settings</c>, <c>GET /settings/admin</c> e <c>PUT /settings</c>: <c>{ settings: {...} }</c>.</summary>
public sealed record SettingsEnvelope(JsonObject Settings);

/// <summary>Auditoria das configurações (mesmos nomes de ação do Nest).</summary>
public static class SettingsAuditActions
{
    public const string Updated = "settings.updated";
    public const string PixChanged = "settings.pix_changed";
    public const string GatewayChanged = "settings.gateway_changed";
}

public sealed record GetPublicSettingsQuery : IQuery<SettingsEnvelope>;

public sealed record GetAdminSettingsQuery : IQuery<SettingsEnvelope>;

/// <param name="Body">Corpo do PUT. Campos ausentes não mudam; chaves desconhecidas são ignoradas.</param>
public sealed record UpdateStoreSettingsCommand(JsonObject Body, AuditActor Actor) : ICommand<SettingsEnvelope>;

internal static class SettingsDocument
{
    public static readonly string[] HomeSectionKeys =
        ["hero", "dailyPick", "manifesto", "collections", "stats", "featured", "process", "stories", "events", "testimonials", "cta"];

    public static readonly string[] OrderFieldKeys =
        ["deceased", "company", "recurring", "restrictions", "cardMessage", "deliveryInstructions", "deliveryPhoto", "approval"];

    public static readonly string[] MessageTemplateKeys = ["orderConfirmation", "deliveryUpdate", "occasionReminder", "abandonedCart"];

    public static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string DefaultHomeSectionsJson() =>
        new JsonArray([.. HomeSectionKeys.Select(k => (JsonNode)new JsonObject { ["key"] = k, ["enabled"] = true })]).ToJsonString();

    public static JsonNode ParseOr(string json, JsonNode fallback)
    {
        try
        {
            return JsonNode.Parse(json) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    /// <summary>Monta o documento no formato do Nest. <paramref name="gateway"/> vem de <c>PaymentSettings</c>.</summary>
    public static JsonObject Build(StoreSettings s, PaymentSettings? gateway, StorefrontSettings? storefront, TenantId tenantId, bool persisted)
    {
        var homeSections = ParseOr(s.HomeSectionsJson, new JsonArray()) as JsonArray;
        var document = new JsonObject
        {
            ["giftCardPrice"] = s.GiftCardPriceCents,
            ["deliveryFee"] = s.DeliveryFeeCents,
            ["alertEmails"] = s.AlertEmails,
            ["paymentGateway"] = gateway?.UseMercadoPago == true ? "mercadopago" : "none",
            ["mercadoPagoOfflineFallbackEnabled"] = gateway?.OfflineFallbackEnabled ?? false,
            ["checkoutStrictWorkflow"] = s.CheckoutStrictWorkflow,
            ["assemblyQueueEnabled"] = s.AssemblyQueueEnabled,
            ["bouquetApprovalEnabled"] = s.BouquetApprovalEnabled,
            ["bouquetApprovalWindowMinutes"] = s.BouquetApprovalWindowMinutes,
            ["bouquetApprovalOnTimeout"] = s.BouquetApprovalOnTimeout,
            ["pixKey"] = gateway?.PixKey ?? string.Empty,
            ["pixReceiverName"] = gateway?.PixReceiverName ?? string.Empty,
            ["pixCity"] = gateway?.PixCity ?? string.Empty,
            ["whatsappNumber"] = s.WhatsappNumber,
            // Arranjo do dia: fonte única na vitrine (StorefrontSettings), a mesma que GET /daily-pick lê.
            ["deliveryTimeCutoffHour"] = storefront?.CutoffHour ?? StorefrontSettings.DefaultCutoffHour,
            ["dailyPickProductId"] = storefront?.DailyPickProductId?.ToString() ?? string.Empty,
            ["theme"] = ThemeSchema.WithDefaults(ParseOr(s.ThemeJson, new JsonObject()) as JsonObject),
            ["homeSections"] = homeSections is { Count: > 0 } ? homeSections : JsonNode.Parse(DefaultHomeSectionsJson()),
            ["savedThemes"] = ParseOr(s.SavedThemesJson, new JsonArray()),
            ["orderFields"] = ParseOr(s.OrderFieldsJson, new JsonArray()),
            ["messageTemplates"] = ParseOr(s.MessageTemplatesJson, new JsonArray()),
            ["giftCardTemplates"] = ParseOr(s.GiftCardTemplatesJson, new JsonArray()),
            ["inventorySourceOfTruth"] = s.InventorySourceOfTruth,
        };

        // id primeiro, como o toJSON do Nest; sem registro salvo, a loja ainda usa os padrões e o id é o da loja.
        var result = new JsonObject { ["id"] = persisted ? s.Id.ToString() : tenantId.ToString() };
        foreach (var (key, value) in document)
        {
            result[key] = value?.DeepClone();
        }

        result["createdAt"] = Iso(s.CreatedAt);
        result["updatedAt"] = Iso(s.UpdatedAt);
        return result;
    }
}

internal sealed class StoreSettingsReader(
    ITenantContext tenantContext, IStoreSettingsRepository settings, IPaymentRepository payments, IStorefrontStore storefront, TimeProvider clock)
{
    public async Task<(StoreSettings Store, PaymentSettings? Gateway, StorefrontSettings? Storefront, bool Persisted)> LoadAsync(CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        var stored = await settings.GetAsync(cancellationToken);
        var store = stored ?? StoreSettings.For(tenantId, clock.GetUtcNow());
        return (store, await payments.GetSettingsAsync(cancellationToken), await storefront.GetSettingsAsync(cancellationToken), stored is not null);
    }

    public JsonObject Document(StoreSettings store, PaymentSettings? gateway, StorefrontSettings? storefront, bool persisted) =>
        SettingsDocument.Build(store, gateway, storefront, tenantContext.RequiredTenantId, persisted);
}

internal sealed class StoreSettingsQueryHandlers(StoreSettingsReader reader, Fiscal.OnlineFiscalPolicy onlineFiscal)
    : IQueryHandler<GetPublicSettingsQuery, SettingsEnvelope>,
      IQueryHandler<GetAdminSettingsQuery, SettingsEnvelope>
{
    public async Task<Result<SettingsEnvelope>> Handle(GetPublicSettingsQuery request, CancellationToken cancellationToken)
    {
        var (store, gateway, storefront, persisted) = await reader.LoadAsync(cancellationToken);
        var document = reader.Document(store, gateway, storefront, persisted);
        // O token já nem entra no documento; alertEmails (e-mails internos, alvo de spam) e o fallback offline ficam de fora.
        document.Remove("alertEmails");
        document.Remove("mercadoPagoOfflineFallbackEnabled");
        document["buyerDocumentRequired"] = await onlineFiscal.AppliesAsync(cancellationToken); // entrega com nota: o checkout pede CPF/CNPJ
        return new SettingsEnvelope(document);
    }

    public async Task<Result<SettingsEnvelope>> Handle(GetAdminSettingsQuery request, CancellationToken cancellationToken)
    {
        var (store, gateway, storefront, persisted) = await reader.LoadAsync(cancellationToken);
        var document = reader.Document(store, gateway, storefront, persisted);
        document["mercadoPagoAccessTokenConfigured"] = gateway?.MercadoPagoTokenCiphertext is not null;
        return new SettingsEnvelope(document);
    }
}

internal sealed partial class UpdateStoreSettingsHandler(
    ITenantContext tenantContext,
    StoreSettingsReader reader,
    IStoreSettingsRepository settings,
    IPaymentRepository payments,
    ISecretProtector secrets,
    IStorefrontStore storefrontStore,
    IAuditRepository audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : ICommandHandler<UpdateStoreSettingsCommand, SettingsEnvelope>
{
    public static readonly Error GatewayNotAllowed =
        Error.Forbidden("FORBIDDEN", "Receber via gateway de pagamento é exclusivo do plano Profissional.");

    public async Task<Result<SettingsEnvelope>> Handle(UpdateStoreSettingsCommand request, CancellationToken cancellationToken)
    {
        var body = request.Body;
        var tenant = tenantContext.Tenant!;
        var now = clock.GetUtcNow();
        var issues = new List<string>();
        var (store, gateway, storefront, persisted) = await reader.LoadAsync(cancellationToken);

        var patch = ReadScalars(body, issues);
        var dailyPick = ReadDailyPick(body, issues);
        var theme = ReadTheme(body, store, issues);
        var homeSections = ReadList(body, "homeSections", SettingsDocument.HomeSectionKeys.Length, issues, ValidateHomeSection);
        var savedThemes = ReadList(body, "savedThemes", 24, issues, ValidateSavedTheme);
        var orderFields = ReadList(body, "orderFields", SettingsDocument.OrderFieldKeys.Length, issues, ValidateOrderField);
        var templates = ReadList(body, "messageTemplates", SettingsDocument.MessageTemplateKeys.Length, issues, ValidateTemplate);
        var giftCardTemplates = ReadGiftCardTemplates(body, issues);
        var gatewayPatch = ReadGatewayPatch(body, issues);

        if (issues.Count > 0)
        {
            return Error.Validation("VALIDATION_ERROR", "Dados inválidos.", issues);
        }

        if (homeSections is not null && homeSections.Select(h => h!["key"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != homeSections.Count)
        {
            return Error.Validation("VALIDATION_ERROR", "homeSections não pode repetir a mesma seção.");
        }

        if (giftCardTemplates is not null && giftCardTemplates.Select(t => t!["id"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != giftCardTemplates.Count)
        {
            return Error.Validation("VALIDATION_ERROR", "giftCardTemplates não pode repetir o mesmo id.");
        }

        if (!persisted)
        {
            settings.Add(store);
        }

        var gatewayResult = ApplyGateway(gatewayPatch, gateway, tenant);
        if (gatewayResult.IsFailure)
        {
            return gatewayResult.Error;
        }

        gateway = gatewayResult.Value;
        storefront = ApplyDailyPick(dailyPick, storefront, tenant);

        store.UpdateScalars(patch, now);
        store.UpdateDocuments(
            theme?.ToJsonString(),
            homeSections?.ToJsonString(),
            savedThemes?.ToJsonString(),
            orderFields?.ToJsonString(),
            templates?.ToJsonString(),
            now,
            giftCardTemplates?.ToJsonString());

        var changed = body.Select(p => p.Key).Where(IsKnown).ToList();
        var touchedPix = changed.Any(k => k.StartsWith("pix", StringComparison.Ordinal));
        var touchedGateway = changed.Any(k => k is "paymentGateway" or "mercadoPagoAccessToken" or "mercadoPagoOfflineFallbackEnabled");
        // Chave Pix e token do gateway redirecionam dinheiro: ganham ação própria. Registra QUE mudou, nunca o valor.
        audit.Add(AuditEntry.Record(
            tenant.Id,
            touchedPix ? SettingsAuditActions.PixChanged : touchedGateway ? SettingsAuditActions.GatewayChanged : SettingsAuditActions.Updated,
            request.Actor,
            "settings",
            store.Id.ToString(),
            touchedPix ? "Dados de recebimento via Pix alterados"
                : touchedGateway ? "Gateway de pagamento alterado"
                : $"Configurações alteradas ({changed.Count} campo(s))",
            now));

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return new SettingsEnvelope(reader.Document(store, gateway, storefront, persisted: true));
    }

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "giftCardPrice", "deliveryFee", "alertEmails", "paymentGateway", "mercadoPagoOfflineFallbackEnabled", "checkoutStrictWorkflow",
        "assemblyQueueEnabled", "bouquetApprovalEnabled", "bouquetApprovalWindowMinutes", "bouquetApprovalOnTimeout", "mercadoPagoAccessToken",
        "pixKey", "pixReceiverName", "pixCity", "whatsappNumber", "deliveryTimeCutoffHour", "dailyPickProductId", "theme", "homeSections",
        "savedThemes", "orderFields", "messageTemplates", "giftCardTemplates", "inventorySourceOfTruth",
    };

    private static bool IsKnown(string key) => Known.Contains(key);

    private Result<PaymentSettings?> ApplyGateway(GatewayPatch patch, PaymentSettings? gateway, ResolvedTenant tenant)
    {
        if (!patch.Any)
        {
            return gateway;
        }

        var useGateway = patch.Gateway is null ? gateway?.UseMercadoPago ?? false : patch.Gateway == "mercadopago";
        if (patch.Gateway == "mercadopago" && !PlanCatalog.For(tenant.EffectivePlan).Allows(PlanFeature.PaymentGateway))
        {
            return GatewayNotAllowed;
        }

        var pixKey = (patch.PixKey ?? gateway?.PixKey ?? string.Empty).Trim();
        if (patch.OfflineFallback == true && pixKey.Length == 0)
        {
            return Error.Validation("VALIDATION_ERROR", "Configure a chave Pix antes de habilitar o fallback offline.");
        }

        if (gateway is null)
        {
            gateway = PaymentSettings.For(tenant.Id);
            payments.Add(gateway);
        }

        gateway.Update(
            useGateway,
            patch.OfflineFallback ?? gateway.OfflineFallbackEnabled,
            pixKey,
            patch.PixReceiverName ?? gateway.PixReceiverName,
            patch.PixCity ?? gateway.PixCity);
        if (patch.Token is { } token)
        {
            gateway.SetMercadoPagoToken(token.Trim().Length == 0 ? null : secrets.Protect(token.Trim(), SecretContexts.MercadoPagoToken(tenant.Id)));
        }

        return gateway;
    }

    /// <summary>
    /// Arranjo do dia no MESMO registro que <c>GET /daily-pick</c> lê (<c>StorefrontSettings</c> da vitrine, pela regra
    /// do próprio agregado) e na mesma transação do resto do PUT. Campo ausente não muda; <c>""</c> limpa o produto.
    /// </summary>
    private StorefrontSettings? ApplyDailyPick(DailyPickPatch patch, StorefrontSettings? current, ResolvedTenant tenant)
    {
        if (!patch.Any)
        {
            return current;
        }

        var settings = current;
        if (settings is null)
        {
            settings = new StorefrontSettings(tenant.Id);
            storefrontStore.Add(settings);
        }

        var productId = patch.ProductTouched ? patch.ProductId : settings.DailyPickProductId;
        _ = settings.Set(productId, patch.CutoffHour); // hora já validada (0–23) na leitura do corpo: não falha
        return settings;
    }

    private sealed record DailyPickPatch(bool ProductTouched, Guid? ProductId, int? CutoffHour)
    {
        public bool Any => ProductTouched || CutoffHour is not null;
    }

    private static DailyPickPatch ReadDailyPick(JsonObject body, List<string> issues)
    {
        var cutoff = Int(body, "deliveryTimeCutoffHour", issues, 0, 23);
        if (!body.TryGetPropertyValue("dailyPickProductId", out var node))
        {
            return new DailyPickPatch(false, null, cutoff);
        }

        var text = node is null ? string.Empty : Text(body, "dailyPickProductId", issues, 64)?.Trim();
        if (text is null)
        {
            return new DailyPickPatch(false, null, cutoff);
        }

        if (text.Length == 0)
        {
            return new DailyPickPatch(true, null, cutoff);
        }

        if (!Guid.TryParse(text, out var id))
        {
            issues.Add("dailyPickProductId deve ser o id de um produto.");
            return new DailyPickPatch(false, null, cutoff);
        }

        return new DailyPickPatch(true, id, cutoff);
    }

    // ── Leitura do corpo (validações equivalentes ao class-validator do Nest) ──

    private sealed record GatewayPatch(string? Gateway, bool? OfflineFallback, string? PixKey, string? PixReceiverName, string? PixCity, string? Token)
    {
        public bool Any => Gateway is not null || OfflineFallback is not null || PixKey is not null || PixReceiverName is not null || PixCity is not null || Token is not null;
    }

    private static GatewayPatch ReadGatewayPatch(JsonObject body, List<string> issues)
    {
        var gateway = Text(body, "paymentGateway", issues, 16);
        if (gateway is not null and not ("none" or "mercadopago"))
        {
            issues.Add("paymentGateway deve ser none ou mercadopago.");
        }

        return new GatewayPatch(
            gateway,
            Bool(body, "mercadoPagoOfflineFallbackEnabled", issues),
            Text(body, "pixKey", issues, 77),
            Text(body, "pixReceiverName", issues, 25),
            Text(body, "pixCity", issues, 15),
            Text(body, "mercadoPagoAccessToken", issues, 512));
    }

    private static StoreSettingsPatch ReadScalars(JsonObject body, List<string> issues)
    {
        var onTimeout = Text(body, "bouquetApprovalOnTimeout", issues, 8);
        if (onTimeout is not null and not ("ship" or "hold"))
        {
            issues.Add("bouquetApprovalOnTimeout deve ser ship ou hold.");
        }

        var inventory = Text(body, "inventorySourceOfTruth", issues, 16);
        if (inventory is not null and not ("product" or "balance"))
        {
            issues.Add("inventorySourceOfTruth deve ser product ou balance.");
        }

        return new StoreSettingsPatch(
            Int(body, "giftCardPrice", issues, 0, int.MaxValue),
            Int(body, "deliveryFee", issues, 0, int.MaxValue),
            Text(body, "alertEmails", issues, 2000),
            Bool(body, "checkoutStrictWorkflow", issues),
            Bool(body, "assemblyQueueEnabled", issues),
            Bool(body, "bouquetApprovalEnabled", issues),
            Int(body, "bouquetApprovalWindowMinutes", issues, 1, 240),
            onTimeout,
            Text(body, "whatsappNumber", issues, 40),
            inventory);
    }

    private static JsonObject? ReadTheme(JsonObject body, StoreSettings store, List<string> issues)
    {
        if (!body.TryGetPropertyValue("theme", out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonObject patch)
        {
            issues.Add("theme deve ser um objeto.");
            return null;
        }

        return ThemeSchema.Merge(SettingsDocument.ParseOr(store.ThemeJson, new JsonObject()) as JsonObject, patch, issues);
    }

    private static string? Text(JsonObject body, string key, List<string> issues, int max)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonValue v || !v.TryGetValue<string>(out var text))
        {
            issues.Add($"{key} deve ser um texto.");
            return null;
        }

        if (text.Length > max)
        {
            issues.Add($"{key} deve ter no máximo {max} caracteres.");
            return null;
        }

        return text;
    }

    private static bool? Bool(JsonObject body, string key, List<string> issues)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue v && v.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        issues.Add($"{key} deve ser verdadeiro ou falso.");
        return null;
    }

    private static int? Int(JsonObject body, string key, List<string> issues, int min, int max)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue v && v.TryGetValue<int>(out var number) && number >= min && number <= max)
        {
            return number;
        }

        issues.Add($"{key} deve ser um inteiro entre {min} e {max}.");
        return null;
    }

    private static JsonArray? ReadList(JsonObject body, string key, int max, List<string> issues, Func<JsonObject, string?> validate)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonArray array || array.Count > max)
        {
            issues.Add($"{key} deve ser uma lista de até {max} itens.");
            return null;
        }

        var result = new JsonArray();
        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                issues.Add($"{key}: item inválido.");
                continue;
            }

            if (validate(obj) is { } problem)
            {
                issues.Add($"{key}: {problem}");
                continue;
            }

            result.Add(obj.DeepClone());
        }

        return result;
    }

    private static string? ValidateHomeSection(JsonObject item) =>
        Str(item, "key") is { } key && SettingsDocument.HomeSectionKeys.Contains(key) && item["enabled"] is JsonValue e && e.TryGetValue<bool>(out _)
            ? null
            : "seção inválida (key e enabled são obrigatórios).";

    private static string? ValidateOrderField(JsonObject item) =>
        Str(item, "key") is { } key && SettingsDocument.OrderFieldKeys.Contains(key)
            && item["enabled"] is JsonValue e && e.TryGetValue<bool>(out _)
            && item["required"] is JsonValue r && r.TryGetValue<bool>(out _)
            ? null
            : "campo inválido (key, enabled e required são obrigatórios).";

    private static string? ValidateTemplate(JsonObject item) =>
        Str(item, "key") is { } key && SettingsDocument.MessageTemplateKeys.Contains(key) && Str(item, "body") is { Length: <= 500 }
            ? null
            : "mensagem inválida (key e body de até 500 caracteres).";

    private static string? ValidateSavedTheme(JsonObject item) =>
        Str(item, "id") is { Length: > 0 and <= 60 } && Str(item, "name") is { Length: > 0 and <= 60 } && item["style"] is JsonObject
            ? null
            : "tema inválido (id, name e style são obrigatórios).";

    private static string? Str(JsonObject item, string key) =>
        item[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static decimal? Num(JsonObject item, string key)
    {
        if (item[key] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<decimal>(out var d))
        {
            return d;
        }

        if (v.TryGetValue<double>(out var f) && double.IsFinite(f))
        {
            return (decimal)f;
        }

        return null;
    }

    private static JsonArray? ReadGiftCardTemplates(JsonObject body, List<string> issues)
    {
        if (!body.TryGetPropertyValue("giftCardTemplates", out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonArray array || array.Count > 8)
        {
            issues.Add("giftCardTemplates deve ser uma lista de até 8 itens.");
            return null;
        }

        var result = new JsonArray();
        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                issues.Add("giftCardTemplates: item inválido.");
                continue;
            }

            var id = Str(obj, "id");
            var name = Str(obj, "name");
            var frontImage = Str(obj, "frontImage");
            var backImage = obj.ContainsKey("backImage") ? Str(obj, "backImage") : string.Empty;
            var finish = Str(obj, "finish");
            var inkColor = Str(obj, "inkColor");
            var widthMm = Num(obj, "widthMm");
            var heightMm = Num(obj, "heightMm");
            var active = false;
            var hasActive = obj["active"] is JsonValue av && av.TryGetValue(out active);
            var textBox = obj["textBox"] as JsonObject;
            var x = textBox is not null ? Num(textBox, "x") : null;
            var y = textBox is not null ? Num(textBox, "y") : null;
            var w = textBox is not null ? Num(textBox, "w") : null;
            var h = textBox is not null ? Num(textBox, "h") : null;

            if (id is null || !GiftCardIdRegex().IsMatch(id)
                || name is not { Length: >= 1 and <= 60 }
                || frontImage is null || frontImage.Length > 500 || !ImageUrlRegex().IsMatch(frontImage)
                || backImage is null || backImage.Length > 500 || (backImage.Length > 0 && !ImageUrlRegex().IsMatch(backImage))
                || finish is not ("printed" or "handwritten")
                || inkColor is null || !HexColorRegex().IsMatch(inkColor)
                || widthMm is not (>= 50 and <= 250)
                || heightMm is not (>= 50 and <= 250)
                || !hasActive
                || x is not (>= 0 and <= 90)
                || y is not (>= 0 and <= 90)
                || w is not (>= 10 and <= 100)
                || h is not (>= 10 and <= 100))
            {
                issues.Add("giftCardTemplates: modelo inválido.");
                continue;
            }

            result.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["frontImage"] = frontImage,
                ["backImage"] = backImage,
                ["finish"] = finish,
                ["textBox"] = new JsonObject
                {
                    ["x"] = x.Value,
                    ["y"] = y.Value,
                    ["w"] = Math.Min(w.Value, 100 - x.Value),
                    ["h"] = Math.Min(h.Value, 100 - y.Value),
                },
                ["inkColor"] = inkColor.ToLowerInvariant(),
                ["widthMm"] = widthMm.Value,
                ["heightMm"] = heightMm.Value,
                ["active"] = active,
            });
        }

        return result;
    }

    [GeneratedRegex(@"^[a-z0-9-]{1,40}$")]
    private static partial Regex GiftCardIdRegex();

    [GeneratedRegex(@"^(\/\S*|https:\/\/\S+)$")]
    private static partial Regex ImageUrlRegex();

    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();
}
