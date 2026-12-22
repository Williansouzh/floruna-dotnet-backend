using Floruna.Application.Abstractions;
using Floruna.Application.I18n;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Ordering;
using Floruna.Domain.Settings;

namespace Floruna.Application.Fiscal;

/// <summary>
/// Avisa a loja, nos e-mails de alerta das configurações, que uma nota foi recusada e está parada. Sem e-mail cadastrado, o motivo
/// aparece só no pedido.
/// </summary>
internal sealed class FiscalRejectedEmailHandler(IOrderRepository orders, IStoreSettingsRepository settings, IEmailDelivery email, IMailTextFactory mailText)
    : INotificationHandler<DomainEventNotification<FiscalNoteRejected>>
{
    private static readonly char[] Separators = [',', ';', '\n', '\r', ' '];

    public async Task Handle(DomainEventNotification<FiscalNoteRejected> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!email.IsEnabled)
        {
            return;
        }

        var recipients = ((await settings.GetAsync(cancellationToken))?.AlertEmails ?? string.Empty)
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries).Where(a => a.Contains('@', StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (recipients.Count == 0 || await orders.GetAsync(new OrderId(notification.Event.OrderId), cancellationToken) is not { } order)
        {
            return;
        }

        var t = await mailText.CreateAsync(null, cancellationToken);
        var body = $"{t.T("fiscalRejected.intro", ("name", order.Customer.Name), ("total", t.Money(order.TotalCents)))}\n\n" +
            $"{t.T("fiscalRejected.reason")}: {notification.Event.Reason}\n\n{t.T("fiscalRejected.footer")}";
        foreach (var to in recipients)
        {
            await email.DeliverAsync(new EmailMessage(to, t.T("fiscalRejected.subject", ("store", t.StoreName)), body), cancellationToken);
        }
    }
}
