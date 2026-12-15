using System.Collections.Concurrent;
using System.Globalization;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Audit;
using Floruna.Domain.Ordering;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Shipping;

/// <summary>A etiqueta do pedido como o painel a vê. <c>PrintUrl</c> vem do pedido (tem o endereço do destinatário, por isso some na LGPD).</summary>
public sealed record ShippingLabelResponse(
    string OrderId, string Status, string Protocol, string TrackingCode, string ShipmentStatus, long PriceCents, string PrintUrl, string LastError,
    string CreatedAt, string UpdatedAt)
{
    public static ShippingLabelResponse From(ShippingLabel label, Order order)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(order);
        return new(
            label.OrderId.ToString(), label.Status, label.Protocol, label.TrackingCode, label.ShipmentStatus, label.PriceCents, order.Shipping?.LabelUrl ?? string.Empty, label.LastError,
            CatalogMapping.Iso(label.CreatedAt)!, CatalogMapping.Iso(label.UpdatedAt)!);
    }
}

/// <summary>
/// Gera a etiqueta: carrinho → pagamento (saldo do Melhor Envio) → geração → link de impressão e rastreio.
/// Cada passo é gravado ao dar certo, então repetir depois de uma falha RETOMA do passo seguinte e nunca paga duas vezes.
/// <paramref name="InvoiceKey"/>: chave da NF-e (44 dígitos), só quando a loja está configurada para envio comercial.
/// </summary>
public sealed record GenerateShippingLabelCommand(Guid OrderId, string? InvoiceKey, AuditActor Actor) : ICommand<ShippingLabelResponse>;

public sealed record GetShippingLabelQuery(Guid OrderId) : IQuery<ShippingLabelResponse>;

/// <summary>Consulta o rastreio no Melhor Envio e atualiza a etiqueta e o pedido.</summary>
public sealed record RefreshShippingLabelCommand(Guid OrderId) : ICommand<ShippingLabelResponse>;

public sealed record CancelShippingLabelCommand(Guid OrderId, AuditActor Actor) : ICommand<ShippingLabelResponse>;

internal sealed class GenerateShippingLabelValidator : AbstractValidator<GenerateShippingLabelCommand>
{
    public GenerateShippingLabelValidator() =>
        RuleFor(x => x.InvoiceKey).Must(v => string.IsNullOrWhiteSpace(v) || (TaxDocument.Digits(v).Length == 44 && v.Count(char.IsDigit) == v.Trim().Length))
            .WithMessage("A chave da NF-e tem 44 dígitos.");
}

internal sealed class ShippingLabelHandlers(
    IOrderRepository orders,
    IShippingLabelRepository labels,
    IShippingSettingsRepository settingsRepository,
    IShippingConnectionRepository connections,
    ICatalogQueries catalog,
    IMelhorEnvioClient client,
    MelhorEnvioSession session,
    IAuditRepository audit,
    ITenantContext tenantContext,
    IOptions<MelhorEnvioSettings> options,
    IUnitOfWork unitOfWork,
    TimeProvider clock)
    : ICommandHandler<GenerateShippingLabelCommand, ShippingLabelResponse>,
      IQueryHandler<GetShippingLabelQuery, ShippingLabelResponse>,
      ICommandHandler<RefreshShippingLabelCommand, ShippingLabelResponse>,
      ICommandHandler<CancelShippingLabelCommand, ShippingLabelResponse>
{
    /// <summary>Um pedido por vez: dois cliques simultâneos não compram a mesma etiqueta duas vezes. A fila é por processo (a API roda numa instância); o índice único do banco cobre o resto.</summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> OrderLocks = new();

    public async Task<Result<ShippingLabelResponse>> Handle(GenerateShippingLabelCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await LockedAsync(request.OrderId, ct => GenerateAsync(request, ct), cancellationToken);
    }

    public async Task<Result<ShippingLabelResponse>> Handle(GetShippingLabelQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (label, order) = await LoadAsync(request.OrderId, cancellationToken);
        return label is null || order is null ? ShippingLabelErrors.NoLabel : ShippingLabelResponse.From(label, order);
    }

    public async Task<Result<ShippingLabelResponse>> Handle(RefreshShippingLabelCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await LockedAsync(request.OrderId, ct => RefreshAsync(request, ct), cancellationToken);
    }

    public async Task<Result<ShippingLabelResponse>> Handle(CancelShippingLabelCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await LockedAsync(request.OrderId, ct => CancelAsync(request, ct), cancellationToken);
    }

    private static async Task<Result<ShippingLabelResponse>> LockedAsync(Guid orderId, Func<CancellationToken, Task<Result<ShippingLabelResponse>>> body, CancellationToken cancellationToken)
    {
        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await body(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private static Error Map(Error error) =>
        // O painel trata 401 como "sessão expirada": uma conta do Melhor Envio recusada não é isso.
        error.Type == ErrorType.Unauthorized ? ShippingConnectionErrors.NotConnected : error;

    private async Task<(ShippingLabel? Label, Order? Order)> LoadAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var label = await labels.GetByOrderAsync(orderId, cancellationToken);
        var order = label is null ? null : await orders.GetAsync(new OrderId(orderId), cancellationToken);
        return (label, order);
    }

    private async Task<Result<ShippingConnection>> UsableConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = await connections.GetAsync(cancellationToken);
        return connection is null || !connection.IsUsable || connection.Environment != options.Value.Environment
            ? ShippingConnectionErrors.NotConnected
            : connection;
    }

    private async Task<Result<ShippingLabelResponse>> GenerateAsync(GenerateShippingLabelCommand request, CancellationToken cancellationToken)
    {
        var order = await orders.GetAsync(new OrderId(request.OrderId), cancellationToken);
        if (order is null)
        {
            return ShippingLabelErrors.OrderNotFound;
        }

        if (order.Shipping is not { Provider: ShippingProviders.MelhorEnvio } shipping)
        {
            return ShippingLabelErrors.NotMelhorEnvio;
        }

        var label = await labels.GetByOrderAsync(request.OrderId, cancellationToken);
        if (label is { Status: ShippingLabelStatuses.Generated })
        {
            return ShippingLabelResponse.From(label, order); // repetir é inofensivo
        }

        if (order.Status is not (OrderStatus.Confirmado or OrderStatus.EmPreparo))
        {
            return ShippingLabelErrors.OrderNotReady;
        }

        var settings = await settingsRepository.GetAsync(cancellationToken);
        if (settings is null || settings.Readiness().Count > 0)
        {
            return ShippingLabelErrors.SettingsIncomplete;
        }

        var invoiceKey = string.IsNullOrWhiteSpace(request.InvoiceKey) ? null : request.InvoiceKey.Trim();
        if (!settings.NonCommercial && invoiceKey is null && label is not { Status: ShippingLabelStatuses.Carted or ShippingLabelStatuses.Purchased })
        {
            return ShippingLabelErrors.InvoiceRequired;
        }

        var connection = await UsableConnectionAsync(cancellationToken);
        if (connection.IsFailure)
        {
            return connection.Error;
        }

        // Passo 1: carrinho.
        if (label is null or { Status: ShippingLabelStatuses.Cancelled })
        {
            var shipment = await BuildShipmentAsync(order, shipping, settings, invoiceKey, cancellationToken);
            if (shipment.IsFailure)
            {
                return shipment.Error;
            }

            var cart = await session.CallAsync(connection.Value, token => client.AddToCartAsync(token, shipment.Value, cancellationToken), cancellationToken);
            if (cart.IsFailure)
            {
                return Map(cart.Error);
            }

            var now = clock.GetUtcNow();
            if (label is null)
            {
                label = ShippingLabel.Start(tenantContext.RequiredTenantId, request.OrderId, cart.Value.Id, cart.Value.Protocol, cart.Value.PriceCents, now);
                labels.Add(label);
            }
            else
            {
                label.Restart(cart.Value.Id, cart.Value.Protocol, cart.Value.PriceCents, now);
            }

            order.RecordShippingLabel(ShippingLabelStatuses.Carted, string.Empty, string.Empty, now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        // Passo 2: pagamento com o saldo da carteira.
        if (label.Status == ShippingLabelStatuses.Carted)
        {
            var paid = await session.ExecuteAsync(connection.Value, token => client.CheckoutAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
            if (paid.IsFailure)
            {
                return await FailedAsync(label, paid.Error, cancellationToken);
            }

            label.MarkPurchased(clock.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        // Passo 3: geração.
        if (label.Status == ShippingLabelStatuses.Purchased)
        {
            var generated = await session.ExecuteAsync(connection.Value, token => client.GenerateAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
            if (generated.IsFailure)
            {
                return await FailedAsync(label, generated.Error, cancellationToken);
            }

            label.MarkGenerated(clock.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        // Link e rastreio: a etiqueta já existe e foi paga, então a falta deles não desfaz nada (o "atualizar" completa depois).
        await SyncAsync(connection.Value, label, order, cancellationToken);
        audit.Add(AuditEntry.Record(
            tenantContext.RequiredTenantId, AuditActions.ShippingLabelGenerated, request.Actor, "order", request.OrderId.ToString(),
            $"Etiqueta {label.Protocol} gerada ({shipping.Carrier} {shipping.ServiceName}); custo {FormatMoney(label.PriceCents)}.", clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return ShippingLabelResponse.From(label, order);
    }

    private async Task<Result<ShippingLabelResponse>> FailedAsync(ShippingLabel label, Error error, CancellationToken cancellationToken)
    {
        // O que parou fica gravado para o painel explicar (e a repetição continua dali).
        label.RecordFailure(error.Message, clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Map(error);
    }

    private async Task<Result<ShippingLabelResponse>> RefreshAsync(RefreshShippingLabelCommand request, CancellationToken cancellationToken)
    {
        var (label, order) = await LoadAsync(request.OrderId, cancellationToken);
        if (label is null || order is null)
        {
            return ShippingLabelErrors.NoLabel;
        }

        if (label.Status is ShippingLabelStatuses.Generated)
        {
            var connection = await UsableConnectionAsync(cancellationToken);
            if (connection.IsFailure)
            {
                return connection.Error;
            }

            var tracking = await session.CallAsync(connection.Value, token => client.TrackAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
            if (tracking.IsFailure)
            {
                return Map(tracking.Error);
            }

            label.RecordTracking(tracking.Value.TrackingCode, tracking.Value.Status, clock.GetUtcNow());
            var printUrl = await EnsurePrintUrlAsync(connection.Value, label, order, cancellationToken);
            order.RecordShippingLabel(label.Status, label.TrackingCode, printUrl, clock.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return ShippingLabelResponse.From(label, order);
    }

    private async Task<Result<ShippingLabelResponse>> CancelAsync(CancelShippingLabelCommand request, CancellationToken cancellationToken)
    {
        var (label, order) = await LoadAsync(request.OrderId, cancellationToken);
        if (label is null || order is null)
        {
            return ShippingLabelErrors.NoLabel;
        }

        if (label.Status == ShippingLabelStatuses.Cancelled)
        {
            return ShippingLabelResponse.From(label, order); // repetir é inofensivo
        }

        if (!label.CanCancel)
        {
            return ShippingLabelErrors.CannotCancel;
        }

        // No carrinho (ainda sem pagar) não há o que cancelar lá: o item só fica esquecido e some do nosso lado.
        if (label.Status is ShippingLabelStatuses.Purchased or ShippingLabelStatuses.Generated)
        {
            var connection = await UsableConnectionAsync(cancellationToken);
            if (connection.IsFailure)
            {
                return connection.Error;
            }

            var cancelled = await session.ExecuteAsync(connection.Value, token => client.CancelAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
            if (cancelled.IsFailure)
            {
                return await FailedAsync(label, cancelled.Error.Type == ErrorType.Conflict ? ShippingLabelErrors.CannotCancel : cancelled.Error, cancellationToken);
            }
        }

        var now = clock.GetUtcNow();
        label.MarkCancelled(now);
        order.RecordShippingLabel(ShippingLabelStatuses.Cancelled, string.Empty, string.Empty, now);
        audit.Add(AuditEntry.Record(
            tenantContext.RequiredTenantId, AuditActions.ShippingLabelCancelled, request.Actor, "order", request.OrderId.ToString(),
            $"Etiqueta {label.Protocol} cancelada.", now));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return ShippingLabelResponse.From(label, order);
    }

    /// <summary>Busca link de impressão e rastreio e espelha no pedido. Falhas aqui são toleradas (a etiqueta já está paga e gerada).</summary>
    private async Task SyncAsync(ShippingConnection connection, ShippingLabel label, Order order, CancellationToken cancellationToken)
    {
        var url = await EnsurePrintUrlAsync(connection, label, order, cancellationToken);

        var tracking = await session.CallAsync(connection, token => client.TrackAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
        if (tracking.IsSuccess)
        {
            label.RecordTracking(tracking.Value.TrackingCode, tracking.Value.Status, clock.GetUtcNow());
        }

        order.RecordShippingLabel(label.Status, label.TrackingCode, url, clock.GetUtcNow());
    }

    /// <summary>
    /// Link de impressão do pedido; busca no Melhor Envio quando ainda não existe. A falha não desfaz a etiqueta paga, mas fica
    /// registrada no <c>LastError</c> para o painel explicar a falta do botão (e o "atualizar" tenta de novo).
    /// </summary>
    private async Task<string> EnsurePrintUrlAsync(ShippingConnection connection, ShippingLabel label, Order order, CancellationToken cancellationToken)
    {
        var current = order.Shipping?.LabelUrl ?? string.Empty;
        if (current.Length > 0)
        {
            return current;
        }

        var print = await session.CallAsync(connection, token => client.PrintAsync(token, label.MelhorEnvioOrderId, cancellationToken), cancellationToken);
        if (print.IsSuccess)
        {
            label.RecordFailure(string.Empty, clock.GetUtcNow());
            return print.Value;
        }

        label.RecordFailure(
            "A etiqueta foi gerada, mas o Melhor Envio não liberou a impressão agora. Use Atualizar rastreio para tentar de novo ou imprima pelo painel do Melhor Envio.",
            clock.GetUtcNow());
        return string.Empty;
    }

    private async Task<Result<MelhorEnvioShipment>> BuildShipmentAsync(Order order, OrderShipping shipping, ShippingSettings settings, string? invoiceKey, CancellationToken cancellationToken)
    {
        if (order.Address is not { } address)
        {
            return ShippingLabelErrors.NotMelhorEnvio;
        }

        if (!TaxDocument.IsValid(shipping.RecipientDocument))
        {
            return ShippingLabelErrors.RecipientDocumentMissing;
        }

        var products = await catalog.GetProductsInOrderAsync([.. order.Items.Select(i => i.ProductId.Value).Distinct()], onlyActive: false, cancellationToken);
        var byId = products.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var lines = order.Items
            .Select(i => new ShippingLine(byId.TryGetValue(i.ProductId.Value.ToString(), out var product) ? product.PackageData : null, i.Quantity))
            .ToList();
        var package = PackageConsolidator.Consolidate(lines, settings.DefaultPackage);
        if (package.IsFailure)
        {
            return ShippingLabelErrors.PackageUnknown;
        }

        var sender = new MelhorEnvioParty(
            settings.SenderName, settings.SenderDocument, settings.SenderDocument.Length == 14, settings.SenderEmail, settings.SenderPhone,
            settings.Street, settings.Number, settings.Complement, settings.Neighborhood, settings.City, settings.State.ToUpperInvariant(), settings.OriginZip);
        var recipient = new MelhorEnvioParty(
            string.IsNullOrWhiteSpace(address.RecipientName) ? order.Customer.Name : address.RecipientName,
            shipping.RecipientDocument, shipping.RecipientDocument.Length == 14, order.Customer.Email ?? string.Empty, TaxDocument.Digits(order.Customer.Phone),
            address.Street, address.Number, address.Complement, address.Neighborhood, address.City, address.State.ToUpperInvariant(), TaxDocument.Digits(address.ZipCode));
        var items = order.Items.Select(i => new MelhorEnvioProduct(i.Name, i.Quantity, i.UnitPriceCents)).ToList();

        return new MelhorEnvioShipment(
            shipping.ServiceId, sender, recipient, items, package.Value, MelhorEnvioInsurance.Declared(order.SubtotalCents, settings.NonCommercial), settings.NonCommercial,
            settings.NonCommercial ? null : invoiceKey, $"Pedido {order.Id.Value.ToString("N", CultureInfo.InvariantCulture)[..8]}");
    }

    private static string FormatMoney(long cents) => string.Create(CultureInfo.InvariantCulture, $"R$ {cents / 100m:0.00}");
}
