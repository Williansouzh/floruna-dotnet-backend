using System.Collections.Concurrent;
using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Application.Payments;
using Floruna.Domain.Delivery;
using Floruna.Domain.Platform;
using Floruna.Domain.Settings;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Shipping;

public sealed record ShippingQuoteItem(Guid? ProductId, int? Quantity);

/// <summary>Carrinho + CEP de destino. O preço vem do catálogo, nunca do cliente.</summary>
public sealed record QuoteShippingCommand(string? ZipCode, IReadOnlyList<ShippingQuoteItem>? Items) : ICommand<ShippingQuoteResponse>;

public sealed record ShippingOptionView(string ServiceId, string Name, string Carrier, long Price, int CarrierDays, int EstimatedDays, string Label);

/// <summary>O que o checkout faz quando não há cotação: <c>flat_rate</c> cobra <c>Fee</c> (taxa padrão da loja); <c>message</c> não cobra e mostra a mensagem.</summary>
public sealed record ShippingFallbackView(string Mode, long Fee, string Message);

/// <summary>
/// <c>Available=false</c>: a loja não oferece frete nacional (plano, desativado ou sem conta conectada); o checkout segue só com entrega local/retirada.
/// <c>Fallback</c> preenchido: o frete deveria existir mas não foi possível cotar agora (a venda não trava).
/// </summary>
public sealed record ShippingQuoteResponse(bool Available, string? Reason, IReadOnlyList<ShippingOptionView> Options, ShippingFallbackView? Fallback, string LocalZonePriority);

public static class ShippingQuoteReasons
{
    public const string PlanNotAllowed = "plan_not_allowed";
    public const string NotEnabled = "not_enabled";
    public const string NotConnected = "not_connected";
    public const string NoService = "no_service";
    public const string Unavailable = "unavailable";

    /// <summary>O CEP cai numa zona de entrega local ativa e a loja escolheu atender essas zonas só com a entrega local.</summary>
    public const string LocalZoneOnly = "local_zone_only";
}

internal sealed class QuoteShippingValidator : AbstractValidator<QuoteShippingCommand>
{
    public QuoteShippingValidator()
    {
        RuleFor(x => x.ZipCode).NotEmpty().Must(z => Cep.ToNumber(z) is not null).WithMessage("CEP inválido: use o formato 00000-000.");
        RuleFor(x => x.Items).NotEmpty().WithMessage("Informe os itens do pedido.");
        RuleFor(x => x.Items).Must(i => i is null || i.Count <= 50).WithMessage("No máximo 50 itens diferentes.");
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.ProductId).NotNull().WithMessage("Produto inválido.");
            item.RuleFor(i => i.Quantity).NotNull().InclusiveBetween(1, 999).WithMessage("Quantidade de 1 a 999.");
        });
    }
}

/// <summary><c>POST /shipping/quote</c>: a cotação que a vitrine mostra.</summary>
internal sealed class QuoteShippingHandler(ShippingQuoter quoter) : ICommandHandler<QuoteShippingCommand, ShippingQuoteResponse>
{
    public Task<Result<ShippingQuoteResponse>> Handle(QuoteShippingCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var quantities = request.Items!.GroupBy(i => i.ProductId!.Value).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity!.Value));
        return quoter.QuoteAsync(request.ZipCode!, quantities, cancellationToken);
    }
}

/// <summary>
/// Cotação do frete nacional. Consolida o carrinho numa embalagem, consulta o Melhor Envio com cache,
/// soma o prazo de produção da loja e, se o serviço falhar, devolve a contingência configurada em vez de erro.
/// Compartilhada entre a vitrine (cotação) e o checkout (que RECOTA ao gravar o pedido: preço de cotação antiga nunca vale).
/// </summary>
internal sealed class ShippingQuoter(
    IDeliveryRepository delivery,
    IShippingSettingsRepository settingsRepository,
    IShippingConnectionRepository connections,
    IStoreSettingsRepository storeSettings,
    ICatalogQueries catalog,
    IMelhorEnvioClient client,
    IShippingRateCache cache,
    ISecretProtector secrets,
    ITenantContext tenantContext,
    IOptions<MelhorEnvioSettings> options,
    IUnitOfWork unitOfWork,
    ILogger<ShippingQuoter> logger,
    TimeProvider clock)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>Renova com folga: um token que vence no meio da cotação do checkout não pode derrubar a venda.</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromDays(1);

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RefreshLocks = new();

    /// <param name="zipCode">CEP de destino (já validado pelo chamador).</param>
    /// <param name="quantities">Produto e quantidade por produto (somadas).</param>
    public async Task<Result<ShippingQuoteResponse>> QuoteAsync(string zipCode, IReadOnlyDictionary<Guid, int> quantities, CancellationToken cancellationToken)
    {
        var plan = tenantContext.Tenant?.EffectivePlan ?? TenantPlan.Free;
        if (!PlanCatalog.For(plan).Allows(PlanFeature.Shipping))
        {
            return Unavailable(ShippingQuoteReasons.PlanNotAllowed, LocalZonePriorities.Both);
        }

        var settings = await settingsRepository.GetAsync(cancellationToken);
        if (settings is not { Enabled: true })
        {
            return Unavailable(ShippingQuoteReasons.NotEnabled, settings?.LocalZonePriority ?? LocalZonePriorities.Both);
        }

        // A loja pode reservar as zonas locais só para a entrega própria (motoboy): nelas não se vende frete nacional.
        if (settings.LocalZonePriority == LocalZonePriorities.LocalOnly
            && Cep.ToNumber(zipCode) is { } zip && await delivery.FindZoneByZipAsync(zip, cancellationToken) is not null)
        {
            return Unavailable(ShippingQuoteReasons.LocalZoneOnly, settings.LocalZonePriority);
        }

        var connection = await connections.GetAsync(cancellationToken);
        if (connection is null || !connection.IsUsable || connection.Environment != options.Value.Environment)
        {
            return Unavailable(ShippingQuoteReasons.NotConnected, settings.LocalZonePriority);
        }

        var lines = await LoadLinesAsync(quantities, cancellationToken);
        if (lines.IsFailure)
        {
            return lines.Error;
        }

        var package = PackageConsolidator.Consolidate([.. lines.Value.Lines.Select(l => new ShippingLine(l.Package, l.Quantity))], settings.DefaultPackage);
        if (package.IsFailure)
        {
            logger.LogWarning("Frete: sem embalagem para cotar ({Code})", package.Error.Code);
            return await FallbackAsync(settings, ShippingQuoteReasons.Unavailable, cancellationToken);
        }

        var calculation = new MelhorEnvioCalculation(settings.OriginZip, TaxDocument.Digits(zipCode), package.Value, lines.Value.SubtotalCents);
        var rates = await RatesAsync(connection, calculation, cancellationToken);
        if (rates.IsFailure && rates.Error.Code == ShippingConnectionErrors.NotConnected.Code)
        {
            // Acesso revogado: não é falha do serviço. Sem token não há preço honesto, então a loja só oferece entrega local até reautorizar.
            return Unavailable(ShippingQuoteReasons.NotConnected, settings.LocalZonePriority);
        }

        if (rates.IsFailure)
        {
            logger.LogWarning("Frete: Melhor Envio indisponível ({Code}): usando a contingência", rates.Error.Code);
            return await FallbackAsync(settings, ShippingQuoteReasons.Unavailable, cancellationToken);
        }

        var enabled = settings.EnabledServices;
        var priced = rates.Value
            .Where(r => r.Error is null && (enabled.Count == 0 || enabled.Contains(r.ServiceId)))
            .Select(r => new ShippingOption(r.ServiceId, r.ServiceName, r.Carrier, r.PriceCents, r.Days, r.Days + settings.ExtraProductionDays))
            .OrderBy(o => o.PriceCents).ThenBy(o => o.EstimatedDays).ThenBy(o => o.Name, StringComparer.Ordinal)
            .Select(o => new ShippingOptionView(o.ServiceId, o.Name, o.Carrier, o.PriceCents, o.CarrierDays, o.EstimatedDays, $"Entrega estimada em até {o.EstimatedDays} dias úteis"))
            .ToList();

        return new ShippingQuoteResponse(true, priced.Count == 0 ? ShippingQuoteReasons.NoService : null, priced, null, settings.LocalZonePriority);
    }

    private static ShippingQuoteResponse Unavailable(string reason, string localZonePriority) => new(false, reason, [], null, localZonePriority);

    private async Task<Result<ShippingQuoteResponse>> FallbackAsync(ShippingSettings settings, string reason, CancellationToken cancellationToken)
    {
        if (settings.FallbackMode == ShippingFallbackModes.Message)
        {
            return new ShippingQuoteResponse(true, reason, [], new ShippingFallbackView(ShippingFallbackModes.Message, 0, settings.FallbackMessage), settings.LocalZonePriority);
        }

        var fee = (await storeSettings.GetAsync(cancellationToken))?.DeliveryFeeCents ?? 0;
        return new ShippingQuoteResponse(true, reason, [], new ShippingFallbackView(ShippingFallbackModes.FlatRate, fee, settings.FallbackMessage), settings.LocalZonePriority);
    }

    private sealed record LoadedLines(IReadOnlyList<ShippingLine> Lines, long SubtotalCents);

    /// <summary>Peso e preço vêm do catálogo da loja. Produto inativo ou de outra loja não existe aqui: erro de validação.</summary>
    private async Task<Result<LoadedLines>> LoadLinesAsync(IReadOnlyDictionary<Guid, int> quantities, CancellationToken cancellationToken)
    {
        var products = await catalog.GetProductsInOrderAsync([.. quantities.Keys], onlyActive: true, cancellationToken);
        if (products.Count != quantities.Count)
        {
            return Error.Validation("VALIDATION_ERROR", "Algum produto do pedido não está disponível.", ["Algum produto do pedido não está disponível."]);
        }

        var lines = new List<ShippingLine>();
        long subtotal = 0;
        foreach (var product in products)
        {
            var quantity = quantities[Guid.Parse(product.Id)];
            var price = product.DiscountPrice ?? product.Price;
            subtotal += price * quantity;
            lines.Add(new ShippingLine(product.PackageData, quantity));
        }

        return new LoadedLines(lines, subtotal);
    }

    private async Task<Result<IReadOnlyList<MelhorEnvioRate>>> RatesAsync(ShippingConnection connection, MelhorEnvioCalculation calculation, CancellationToken cancellationToken)
    {
        var p = calculation.Package;
        var key = string.Create(CultureInfo.InvariantCulture, $"{tenantContext.RequiredTenantId}|{connection.Environment}|{calculation.FromZip}|{calculation.ToZip}|{p.WeightGrams}|{p.HeightCm}|{p.WidthCm}|{p.LengthCm}|{calculation.InsuranceCents / 100}");
        if (cache.TryGet(key, out var cached))
        {
            return Result<IReadOnlyList<MelhorEnvioRate>>.Success(cached);
        }

        var token = await AccessTokenAsync(connection, forceRefresh: false, cancellationToken);
        if (token.IsFailure)
        {
            return token.Error;
        }

        var result = await client.CalculateAsync(token.Value, calculation, cancellationToken);
        if (result.IsFailure && result.Error.Type == ErrorType.Unauthorized)
        {
            // Token recusado antes do vencimento: renova uma vez e repete.
            token = await AccessTokenAsync(connection, forceRefresh: true, cancellationToken);
            if (token.IsFailure)
            {
                return token.Error;
            }

            result = await client.CalculateAsync(token.Value, calculation, cancellationToken);
        }

        if (result.IsSuccess)
        {
            cache.Set(key, result.Value, CacheTtl);
        }

        return result;
    }

    private async Task<Result<string>> AccessTokenAsync(ShippingConnection connection, bool forceRefresh, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        if (!connection.IsUsable)
        {
            return ShippingConnectionErrors.NotConnected;
        }

        if (!forceRefresh && connection.AccessExpiresAt - RefreshMargin > now && secrets.Unprotect(connection.AccessTokenEncrypted, ShippingSecretContexts.AccessToken(tenantId)) is { } current)
        {
            return current;
        }

        // Uma renovação por loja de cada vez: dois checkouts simultâneos não gastam o mesmo refresh token duas vezes.
        var seen = connection.AccessTokenEncrypted;
        var gate = RefreshLocks.GetOrAdd(tenantId.Value, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Quem esperou na fila relê a linha: se outra requisição já renovou, usa o token novo em vez de gastar o refresh de novo.
            await connections.ReloadAsync(connection, cancellationToken);
            if (connection.IsUsable && connection.AccessTokenEncrypted != seen
                && secrets.Unprotect(connection.AccessTokenEncrypted, ShippingSecretContexts.AccessToken(tenantId)) is { } renewed)
            {
                return renewed;
            }

            var refreshToken = secrets.Unprotect(connection.RefreshTokenEncrypted, ShippingSecretContexts.RefreshToken(tenantId));
            if (refreshToken is null || connection.RefreshExpiresAt <= now)
            {
                connection.MarkNeedsReauth(now);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                return ShippingConnectionErrors.NotConnected;
            }

            var refreshed = await client.RefreshAsync(refreshToken, cancellationToken);
            if (refreshed.IsFailure)
            {
                if (refreshed.Error.Type == ErrorType.Unauthorized)
                {
                    // A loja revogou o acesso: não adianta tentar de novo, só reautorizando.
                    connection.MarkNeedsReauth(now);
                    await unitOfWork.SaveChangesAsync(cancellationToken);
                    return ShippingConnectionErrors.NotConnected;
                }

                return refreshed.Error;
            }

            var tokens = refreshed.Value;
            connection.Rotate(
                secrets.Protect(tokens.AccessToken, ShippingSecretContexts.AccessToken(tenantId)),
                secrets.Protect(tokens.RefreshToken, ShippingSecretContexts.RefreshToken(tenantId)),
                tokens.AccessExpiresAt, tokens.RefreshExpiresAt, now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return tokens.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }
}
