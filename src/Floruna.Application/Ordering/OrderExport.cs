using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.SharedKernel;

namespace Floruna.Application.Ordering;

/// <summary><c>GET /orders/export/csv</c>: linhas já formatadas, produzidas sob demanda (memória limitada).</summary>
public sealed record ExportOrdersCsvQuery : IQuery<IAsyncEnumerable<string>>;

/// <summary>Formato do CSV do Nest: separador <c>;</c>, BOM no início, células sempre entre aspas e fórmulas neutralizadas.</summary>
public static class OrderCsv
{
    private static readonly string[] Header =
    [
        "ID", "Data", "Cliente", "Email", "Telefone", "Método", "Status", "Subtotal (R$)", "Desconto (R$)",
        "Frete (R$)", "Cartão (R$)", "Total (R$)", "Produtos",
    ];

    private static readonly Dictionary<string, string> StatusLabels = new()
    {
        ["pendente"] = "Pendente",
        ["confirmado"] = "Confirmado",
        ["em_preparo"] = "Em preparo",
        ["em_entrega"] = "Em entrega",
        ["entregue"] = "Entregue",
        ["cancelado"] = "Cancelado",
    };

    public static string HeaderLine() => "﻿" + string.Join(';', Header) + "\n";

    public static string Row(OrderResponse o, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(zone);
        var created = TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(o.CreatedAt, CultureInfo.InvariantCulture), zone);
        var cells = new[]
        {
            o.Id,
            created.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            o.CustomerName,
            o.CustomerEmail ?? string.Empty,
            o.CustomerPhone,
            o.PaymentMethod,
            StatusLabels.GetValueOrDefault(o.Status, o.Status),
            Money(o.Subtotal), Money(o.Discount), Money(o.DeliveryFee), Money(o.GiftCardFee), Money(o.Total),
            string.Join(" | ", o.Items.Select(i => $"{i.Name} x{i.Quantity}")),
        };
        return string.Join(';', cells.Select(Cell)) + "\n";
    }

    /// <summary>Centavos em "12,50".</summary>
    public static string Money(long cents) =>
        (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>Neutraliza fórmulas ao abrir no Excel/LibreOffice (prefixo <c>'</c>).</summary>
    public static string Cell(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value.Length > 0 && "=+-@\t\r".Contains(value[0], StringComparison.Ordinal) ? "'" + value : value;
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

internal sealed class ExportOrdersCsvHandler(IOrderQueries queries, ITenantContext tenant)
    : IQueryHandler<ExportOrdersCsvQuery, IAsyncEnumerable<string>>
{
    public Task<Result<IAsyncEnumerable<string>>> Handle(ExportOrdersCsvQuery request, CancellationToken cancellationToken)
    {
        var zone = tenant.Tenant?.TimeZoneInfo ?? TimeZoneInfo.Utc;
        return Task.FromResult<Result<IAsyncEnumerable<string>>>(Result<IAsyncEnumerable<string>>.Success(Lines(zone, cancellationToken)));
    }

    private async IAsyncEnumerable<string> Lines(TimeZoneInfo zone, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return OrderCsv.HeaderLine();
        await foreach (var order in queries.StreamAllAsync(cancellationToken))
        {
            yield return OrderCsv.Row(order, zone);
        }
    }
}

/// <summary>Ticket de 5 min para abrir o canal em tempo real de UM pedido; exige o token público do acompanhamento.</summary>
public sealed record IssueOrderRealtimeTicketQuery(Guid OrderId, string? Token) : IQuery<RealtimeTicketResponse>;

public sealed record RealtimeTicketResponse(string Ticket);

internal sealed class IssueOrderRealtimeTicketHandler(Domain.Ordering.IOrderRepository orders, IAccessTokenIssuer tokens, ITenantContext tenant)
    : IQueryHandler<IssueOrderRealtimeTicketQuery, RealtimeTicketResponse>
{
    public async Task<Result<RealtimeTicketResponse>> Handle(IssueOrderRealtimeTicketQuery request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return Error.Unauthorized("AUTHENTICATION_REQUIRED", "Token do pedido ausente.");
        }

        var order = await orders.GetAsync(new Domain.Ordering.OrderId(request.OrderId), cancellationToken);
        if (order is null || !order.CanBeReadWith(request.Token))
        {
            return Domain.Ordering.OrderErrors.NotFound;
        }

        return new RealtimeTicketResponse(tokens.IssueOrderRealtimeTicket(order.Id.Value, tenant.RequiredTenantId.Value));
    }
}
