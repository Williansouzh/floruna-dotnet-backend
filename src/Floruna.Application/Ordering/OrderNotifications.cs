using Floruna.Application.Abstractions;
using Floruna.Application.I18n;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Domain.Ordering;

namespace Floruna.Application.Ordering;

/// <summary>
/// E-mails de pedido, entregues pela OUTBOX: se o SMTP falhar, a outbox tenta de novo
/// com backoff (e não reenvia o que já foi entregue: recibo por handler). Antes, um
/// e-mail perdido no meio do caminho simplesmente sumia.
/// </summary>
internal sealed class OrderEmailHandlers(IOrderRepository orders, IEmailDelivery email, IMailTextFactory mailText)
    : INotificationHandler<DomainEventNotification<OrderPlaced>>,
      INotificationHandler<DomainEventNotification<OrderStatusChanged>>
{
    private static readonly Dictionary<string, string> StatusEmoji = new(StringComparer.Ordinal)
    {
        ["confirmado"] = "✅",
        ["em_preparo"] = "🌸",
        ["em_entrega"] = "🚚",
        ["entregue"] = "🎉",
        ["cancelado"] = "❌",
    };

    public async Task Handle(DomainEventNotification<OrderPlaced> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var order = await orders.GetAsync(notification.Event.OrderId, cancellationToken);
        if (order?.Customer.Email is not { } to || !email.IsEnabled)
        {
            return;
        }

        // O comprador não tem idioma guardado: vale o padrão da loja (o Nest faz o mesmo sem o idioma do cliente).
        var t = await mailText.CreateAsync(null, cancellationToken);
        var lines = string.Join('\n', order.Items.Select(i => $"- {i.Name} x{i.Quantity}: {t.Money(i.UnitPriceCents * i.Quantity)}"));
        await email.DeliverAsync(new EmailMessage(
            to,
            t.T("orderConfirmation.subject", ("store", t.StoreName)),
            $"{t.T("orderConfirmation.heading")}\n\n{t.T("orderConfirmation.intro", ("name", order.Customer.Name))}\n\n{lines}\n" +
            $"{t.T("orderConfirmation.total")}: {t.Money(order.TotalCents)}"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<OrderStatusChanged> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var order = await orders.GetAsync(notification.Event.OrderId, cancellationToken);
        if (order?.Customer.Email is not { } to || !email.IsEnabled)
        {
            return;
        }

        var t = await mailText.CreateAsync(null, cancellationToken);
        var contract = OrderStatusContract.ToContract(notification.Event.To);
        var status = t.T($"orderStatusLabel.{contract}");
        var emoji = StatusEmoji.GetValueOrDefault(contract, "📦");
        await email.DeliverAsync(new EmailMessage(
            to,
            t.T("orderStatus.subject", ("emoji", emoji), ("status", status), ("store", t.StoreName)),
            $"{t.T("orderStatus.heading", ("emoji", emoji), ("status", status))}\n\n{t.T("orderStatus.intro", ("name", order.Customer.Name), ("status", status))}"), cancellationToken);
    }
}
