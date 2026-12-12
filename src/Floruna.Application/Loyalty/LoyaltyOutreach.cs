using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Crm;
using Floruna.Application.I18n;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Domain.Loyalty;
using Floruna.Domain.Ordering;
using Floruna.Domain.Platform;
using Floruna.Domain.Promotions;
using Floruna.Domain.Settings;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;

namespace Floruna.Application.Loyalty;

/// <summary>
/// Réguas de relacionamento (paridade com <c>AbandonedOrderService</c>, <c>OutreachService</c>, o aviso de saldo do
/// <c>LoyaltyExpiryService</c> e o convite para avaliar do Nest). A varredura só MARCA e levanta um evento de domínio,
/// na mesma transação; o e-mail sai pela outbox, com retentativa e sem envio em dobro.
/// <para>
/// Diferenças conscientes: o lembrete de pagamento sai 1 h depois do pedido (o Nest lembra às 3 h e nunca cancela; aqui o
/// pedido é cancelado às 3 h), e as réguas usam marcadores em vez da janela de um dia do cron do Nest: um job parado não
/// deixa ninguém sem aviso, e ninguém recebe duas vezes.
/// </para>
/// </summary>
public sealed record RunOutreachCommand : ICommand<OutreachRun>;

/// <summary>Quantos de cada régua foram enfileirados nesta passada (para o log do job e os testes).</summary>
public sealed record OutreachRun(int PaymentReminders, int ReviewInvites, int ExpiryWarnings, int WinBacks, int OccasionReminders)
{
    public int Total => PaymentReminders + ReviewInvites + ExpiryWarnings + WinBacks + OccasionReminders;
}

/// <summary>Consultas das réguas, sempre na loja corrente (filtro de loja ativo).</summary>
public interface IOutreachQueries
{
    /// <summary>Lojas ativas: o job passa por todas.</summary>
    Task<IReadOnlyList<Guid>> ActiveTenantIdsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderId>> PendingOrdersToRemindAsync(DateTimeOffset createdBefore, DateTimeOffset payableUntil, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderId>> DeliveredOrdersToInviteAsync(DateTimeOffset deliveredBefore, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> AccountsWithCashbackExpiringAsync(DateTimeOffset now, DateTimeOffset until, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> DormantAccountsAsync(DateTimeOffset inactiveSince, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> RemindersDueAsync(DateTimeOffset now, DateTimeOffset until, int limit, CancellationToken cancellationToken);

    /// <summary>Marca a ocorrência do lembrete (um e-mail por data) e devolve o e-mail do cliente; null se já foi tratada.</summary>
    Task<string?> ClaimReminderAsync(Guid reminderId, CancellationToken cancellationToken);
}

internal sealed class RunOutreachHandler(
    IOutreachQueries queries,
    IOrderRepository orders,
    ILoyaltyRepository loyalty,
    ITenantContext tenantContext,
    IUnitOfWork unitOfWork,
    TimeProvider clock) : ICommandHandler<RunOutreachCommand, OutreachRun>
{
    /// <summary>Lembrete de pagamento: o pedido ainda pode ser pago (o cancelamento é em <see cref="Order.PaymentWindow"/>).</summary>
    public static readonly TimeSpan PaymentReminderAfter = TimeSpan.FromHours(1);

    /// <summary>Convite para avaliar: uma semana depois da entrega (como o Nest).</summary>
    public static readonly TimeSpan ReviewInviteAfter = TimeSpan.FromDays(7);

    /// <summary>Aviso de saldo a vencer: 7 dias antes (como o Nest).</summary>
    public const int ExpiryWarningDays = 7;

    /// <summary>Marketing não sai de madrugada: só entre 8 h e 20 h no fuso da loja (o Nest roda às 8, 9 e 11 h).</summary>
    public const int QuietUntilHour = 8;

    public const int QuietFromHour = 20;

    private const int Batch = 100;

    public async Task<Result<OutreachRun>> Handle(RunOutreachCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var tenant = tenantContext.Tenant ?? throw new InvalidOperationException("Réguas exigem loja resolvida.");

        // Transacional: sai a qualquer hora.
        var reminders = 0;
        foreach (var id in await queries.PendingOrdersToRemindAsync(now - PaymentReminderAfter, now + TimeSpan.FromMinutes(15), Batch, cancellationToken))
        {
            reminders += await OnOrderAsync(id, o => o.Status == OrderStatus.Pendente && o.MarkRecoverySent(now), cancellationToken) ? 1 : 0;
        }

        if (!IsDaytime(now, tenant.TimeZone))
        {
            return new OutreachRun(reminders, 0, 0, 0, 0);
        }

        var invites = 0;
        foreach (var id in await queries.DeliveredOrdersToInviteAsync(now - ReviewInviteAfter, Batch, cancellationToken))
        {
            invites += await OnOrderAsync(id, o => o.MarkReviewInviteSent(now), cancellationToken) ? 1 : 0;
        }

        var program = PlanCatalog.For(tenant.EffectivePlan).Allows(PlanFeature.Loyalty) ? await loyalty.GetProgramAsync(cancellationToken) : null;
        if (program is not { Enabled: true })
        {
            return new OutreachRun(reminders, invites, 0, 0, 0);
        }

        var warnings = 0;
        if (program.CashbackExpiryDays > 0)
        {
            foreach (var id in await queries.AccountsWithCashbackExpiringAsync(now, now.AddDays(ExpiryWarningDays), Batch, cancellationToken))
            {
                warnings += await OnAccountAsync(id, a => a.QueueExpiryWarning(now.AddDays(ExpiryWarningDays), program.CashbackMinRedemption, now) > 0, cancellationToken) ? 1 : 0;
            }
        }

        var winBacks = 0;
        var automation = program.Automation;
        if (automation.WinBackPercent > 0)
        {
            var since = now.AddDays(-automation.WinBackAfterDays);
            foreach (var id in await queries.DormantAccountsAsync(since, Batch, cancellationToken))
            {
                winBacks += await OnAccountAsync(id, a => a.QueueWinBack(since, now), cancellationToken) ? 1 : 0;
            }
        }

        var occasions = 0;
        foreach (var id in await queries.RemindersDueAsync(now, now.AddDays(automation.OccasionReminderDays), Batch, cancellationToken))
        {
            occasions += await OnReminderAsync(id, now, cancellationToken) ? 1 : 0;
        }

        return new OutreachRun(reminders, invites, warnings, winBacks, occasions);
    }

    internal static bool IsDaytime(DateTimeOffset now, string timeZone)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var found) ? found : TimeZoneInfo.Utc;
        var hour = TimeZoneInfo.ConvertTime(now, zone).Hour;
        return hour is >= QuietUntilHour and < QuietFromHour;
    }

    private Task<bool> OnOrderAsync(OrderId id, Func<Order, bool> mark, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var order = await orders.GetForUpdateAsync(id, ct);
            if (order is null || !mark(order))
            {
                return false;
            }

            await unitOfWork.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);

    private Task<bool> OnAccountAsync(Guid id, Func<LoyaltyAccount, bool> mark, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var account = await loyalty.GetByIdForUpdateAsync(id, ct);
            if (account is null || !mark(account))
            {
                return false;
            }

            await unitOfWork.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);

    private Task<bool> OnReminderAsync(Guid reminderId, DateTimeOffset now, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            // A ocorrência é tratada uma vez, aderindo ou não: sem isso, quem não aderiu voltaria em toda passada.
            if (await queries.ClaimReminderAsync(reminderId, ct) is not { } email)
            {
                return false;
            }

            var account = await loyalty.GetForUpdateAsync(email, ct);
            var queued = account?.QueueOccasionReminder(reminderId, now) == true;
            await unitOfWork.SaveChangesAsync(ct);
            return queued;
        }, cancellationToken);
}

/// <summary>Cupom pessoal das réguas (paridade com <c>CouponAutomationService.ensurePersonalCoupon</c>).</summary>
internal sealed class PersonalCoupons(ICouponRepository coupons, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
{
    /// <summary>O cliente entende o cupom antes de perguntar.</summary>
    private static readonly Dictionary<string, string> Prefixes = new(StringComparer.Ordinal)
    {
        ["abandoned_cart"] = "VOLTE",
        ["occasion"] = "DATA",
        ["win_back"] = "SAUDADE",
    };

    /// <summary>Reaproveita o cupom vivo da régua; senão emite um novo, com o desconto preso ao teto do programa.</summary>
    public async Task<Coupon?> EnsureAsync(LoyaltyProgram program, string email, string ruleType, int percent, int validDays, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (await coupons.FindLivePersonalAsync(email, ruleType, now, cancellationToken) is { } live)
        {
            return live;
        }

        // O desconto automático respeita o MESMO teto do resto do programa: sem isso, a régua seria o furo do empilhamento.
        var capped = Math.Min(Math.Max(1, percent), Math.Max(1, program.MaxTotalDiscountPercent));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var code = Prefixes[ruleType] + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
            if (await coupons.FindActiveByCodeAsync(code, cancellationToken) is not null)
            {
                continue;
            }

            var created = Coupon.CreatePersonal(tenantContext.RequiredTenantId, code, ruleType, capped, email, now.AddDays(Math.Max(1, validDays)), now);
            if (created.IsFailure)
            {
                return null;
            }

            coupons.Add(created.Value);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return created.Value;
        }

        return null;
    }

    /// <summary>Rótulo legível do benefício (o cupom pessoal é sempre percentual).</summary>
    public static string Describe(Coupon coupon) => $"{coupon.Value}% de desconto";
}

/// <summary>
/// Os e-mails das réguas e da fidelidade. Saem pela outbox: SMTP fora do ar vira retentativa, não e-mail perdido.
/// Texto puro (como os demais e-mails do .NET): o catálogo traz <c>&lt;b&gt;</c> para o HTML do Nest, retirado aqui.
/// </summary>
internal sealed partial class OutreachMailHandlers(
    IOrderRepository orders,
    ILoyaltyRepository loyalty,
    ICrmRepository crm,
    ITenantRepository tenants,
    IStoreSettingsRepository settings,
    ITenantContext tenantContext,
    PersonalCoupons personalCoupons,
    IEmailDelivery email,
    IMailTextFactory mailText,
    IUnitOfWork unitOfWork,
    IOptions<PlatformSettings> platform)
    : INotificationHandler<DomainEventNotification<OrderPaymentReminderDue>>,
      INotificationHandler<DomainEventNotification<OrderReviewInviteDue>>,
      INotificationHandler<DomainEventNotification<LoyaltyTierReached>>,
      INotificationHandler<DomainEventNotification<LoyaltyCashbackExpiring>>,
      INotificationHandler<DomainEventNotification<LoyaltyWinBackDue>>,
      INotificationHandler<DomainEventNotification<LoyaltyOccasionDue>>
{
    /// <summary>Rótulo humano das ocasiões do CRM (o mesmo do Nest).</summary>
    private static readonly Dictionary<string, string> OccasionLabels = new(StringComparer.Ordinal)
    {
        ["aniversario"] = "um aniversário",
        ["casamento"] = "um casamento",
        ["namoro"] = "uma data de namoro",
        ["maes"] = "o Dia das Mães",
        ["outra"] = "uma data especial",
    };

    private static readonly string[] Tones = ["romantico", "sobrio", "corporativo", "botanico", "festivo"];

    public async Task Handle(DomainEventNotification<OrderPaymentReminderDue> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var order = await orders.GetAsync(notification.Event.OrderId, cancellationToken);
        if (order is not { Status: OrderStatus.Pendente, Customer.Email: { } to } || !email.IsEnabled)
        {
            return;
        }

        // Cupom OPCIONAL (nasce desligado): boa parte dos "abandonos" é um Pix pago meia hora depois.
        var program = await ActiveProgramAsync(cancellationToken);
        var coupon = program is { Automation.AbandonedCartPercent: > 0 }
            ? await personalCoupons.EnsureAsync(program, to, "abandoned_cart", program.Automation.AbandonedCartPercent, program.Automation.AbandonedCartValidDays, cancellationToken)
            : null;

        var link = await LinkAsync(order, cancellationToken);
        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var incentive = coupon is null ? string.Empty
            : "\n\n" + Plain(t.T("billing.cartRecovery.incentiveWithLabel", ("code", coupon.Code), ("label", PersonalCoupons.Describe(coupon))));
        await email.DeliverAsync(new EmailMessage(
            to,
            t.T("billing.cartRecovery.subject", ("store", t.StoreName)),
            $"{t.T("billing.greeting", ("name", FirstName(order.Customer.Name)))}\n\n{Plain(t.T("billing.cartRecovery.intro", ("store", t.StoreName)))}{incentive}\n\n" +
            $"{t.T("billing.cartRecovery.cta")}: {store.Url}/checkout/sucesso/{order.Id.Value}?token={link}"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<OrderReviewInviteDue> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var order = await orders.GetAsync(notification.Event.OrderId, cancellationToken);
        if (order is not { Status: OrderStatus.Entregue, Customer.Email: { } to } || !email.IsEnabled)
        {
            return;
        }

        var program = await ActiveProgramAsync(cancellationToken);
        var points = program is null ? 0 : program.ReviewPoints.WithPhotoAndLongText;
        var link = await LinkAsync(order, cancellationToken);
        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var voice = Voice(t, store.Tone, FirstName(order.Customer.Name));
        var reward = points > 0 ? "\n\n" + Plain(t.T("loyalty.reviewInvite.reward", ("points", points))) : string.Empty;
        await email.DeliverAsync(new EmailMessage(
            to,
            t.T("loyalty.reviewInvite.subject", ("tone", voice.Tone), ("cheer", voice.Cheer), ("store", t.StoreName)),
            $"{voice.Greeting}\n\n{Plain(t.T("loyalty.reviewInvite.intro"))}{reward}\n\n" +
            $"{t.T("loyalty.reviewInvite.cta")}: {store.Url}/avaliar/{order.Id.Value}?token={link}"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<LoyaltyTierReached> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var program = await ActiveProgramAsync(cancellationToken);
        var account = await AccountAsync(notification.Event.AccountId, cancellationToken);
        var tier = program?.Tiers.FirstOrDefault(x => x.Key == notification.Event.TierKey);
        if (account is null || tier is null || !email.IsEnabled)
        {
            return;
        }

        // Sem benefício, não há o que anunciar (como o Nest).
        string[] benefits = [.. new[] { tier.DiscountPercent > 0 ? $"{tier.DiscountPercent.ToString("0.##", CultureInfo.InvariantCulture)}% de desconto" : string.Empty, tier.FreeShipping ? "frete grátis" : string.Empty }.Where(b => b.Length > 0)];
        if (benefits.Length == 0)
        {
            return;
        }

        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var voice = Voice(t, store.Tone, FirstName(account.Name));
        await email.DeliverAsync(new EmailMessage(
            account.Email,
            t.T("loyalty.tierReached.subject", ("tone", voice.Tone), ("cheer", voice.Cheer), ("tier", tier.Name), ("store", t.StoreName)),
            $"{voice.Greeting}\n\n{Plain(t.T("loyalty.tierReached.intro", ("store", t.StoreName), ("tier", tier.Name)))}\n\n" +
            $"{Plain(t.T("loyalty.tierReached.benefits", ("benefits", string.Join(" e ", benefits))))}\n\n{t.T("loyalty.tierReached.cta")}: {store.Url}/conta"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<LoyaltyCashbackExpiring> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var e = notification.Event;
        var account = await AccountAsync(e.AccountId, cancellationToken);
        if (account is not { OptInAt: not null } || !email.IsEnabled)
        {
            return;
        }

        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var voice = Voice(t, store.Tone, FirstName(account.Name));
        var daysLeft = Math.Max(0, (int)Math.Floor((e.ExpiresAt - e.OccurredAt).TotalDays));
        var when = t.T("loyalty.cashbackExpiring.when", ("daysLeft", daysLeft));
        var amount = t.Money(e.AmountCents);
        await email.DeliverAsync(new EmailMessage(
            account.Email,
            t.T("loyalty.cashbackExpiring.subject", ("amount", amount), ("when", when)),
            $"{voice.Greeting}\n\n{Plain(t.T("loyalty.cashbackExpiring.intro", ("amount", amount), ("program", voice.Program), ("store", t.StoreName), ("when", when)))}\n\n" +
            $"{t.T("loyalty.cashbackExpiring.cta")}: {store.Url}"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<LoyaltyWinBackDue> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var program = await ActiveProgramAsync(cancellationToken);
        var account = await AccountAsync(notification.Event.AccountId, cancellationToken);
        if (program is not { Automation.WinBackPercent: > 0 } || account is not { OptInAt: not null } || !email.IsEnabled)
        {
            return;
        }

        var coupon = await personalCoupons.EnsureAsync(program, account.Email, "win_back", program.Automation.WinBackPercent, program.Automation.WinBackValidDays, cancellationToken);
        if (coupon is null)
        {
            return;
        }

        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var voice = Voice(t, store.Tone, FirstName(account.Name));
        await email.DeliverAsync(new EmailMessage(
            account.Email,
            t.T("loyalty.winBack.subject", ("tone", voice.Tone), ("store", t.StoreName)),
            $"{voice.Greeting}\n\n{Plain(t.T("loyalty.winBack.intro", ("code", coupon.Code), ("discount", PersonalCoupons.Describe(coupon)), ("store", t.StoreName)))}\n\n" +
            $"{t.T("loyalty.winBack.cta")}: {store.Url}"), cancellationToken);
    }

    public async Task Handle(DomainEventNotification<LoyaltyOccasionDue> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var program = await ActiveProgramAsync(cancellationToken);
        var account = await AccountAsync(notification.Event.AccountId, cancellationToken);
        var reminder = await crm.GetAsync(notification.Event.ReminderId, cancellationToken);
        if (program is null || account is not { OptInAt: not null } || reminder is null || !email.IsEnabled)
        {
            return;
        }

        var coupon = program.Automation.OccasionPercent > 0
            ? await personalCoupons.EnsureAsync(program, account.Email, "occasion", program.Automation.OccasionPercent, program.Automation.OccasionValidDays, cancellationToken)
            : null;
        var store = await StoreAsync(cancellationToken);
        var t = await mailText.CreateAsync(null, cancellationToken);
        var name = reminder.CustomerName.Length > 0 ? reminder.CustomerName : account.Name;
        var voice = Voice(t, store.Tone, FirstName(name));
        var occasion = OccasionLabels.GetValueOrDefault(reminder.Occasion, "uma data especial");
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(tenantContext.Tenant?.TimeZone ?? string.Empty, out var found) ? found : TimeZoneInfo.Utc;
        var date = TimeZoneInfo.ConvertTime(reminder.NextDate, zone).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        var couponLine = coupon is null ? string.Empty : "\n\n" + Plain(t.T("loyalty.occasionReminder.coupon", ("code", coupon.Code)));
        await email.DeliverAsync(new EmailMessage(
            account.Email,
            t.T("loyalty.occasionReminder.subject", ("occasion", occasion), ("date", date)),
            $"{voice.Greeting}\n\n{Plain(t.T("loyalty.occasionReminder.intro", ("store", t.StoreName), ("occasion", occasion), ("date", date)))}{couponLine}\n\n" +
            $"{t.T("loyalty.occasionReminder.cta")}: {store.Url}"), cancellationToken);
    }

    private static string Plain(string html) => HtmlTag().Replace(html, string.Empty);

    private static string FirstName(string name) => string.IsNullOrWhiteSpace(name) ? "cliente" : name.Trim().Split(' ')[0];

    /// <summary>Tom da marca (Configurações → tema): o mesmo <c>select</c> ICU do catálogo do Nest.</summary>
    private static (string Tone, string Cheer, string Greeting, string Program) Voice(MailText t, string tone, string name) =>
        (tone, t.T("loyalty.cheer", ("tone", tone)), t.T("loyalty.greeting", ("tone", tone), ("name", name)), t.T("loyalty.program", ("tone", tone)));

    private async Task<LoyaltyProgram?> ActiveProgramAsync(CancellationToken cancellationToken) =>
        tenantContext.Tenant is { } tenant && PlanCatalog.For(tenant.EffectivePlan).Allows(PlanFeature.Loyalty)
            && await loyalty.GetProgramAsync(cancellationToken) is { Enabled: true } program
            ? program
            : null;

    private async Task<LoyaltyAccount?> AccountAsync(Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransactionAsync(ct => loyalty.GetByIdForUpdateAsync(id, ct), cancellationToken);

    /// <summary>Token novo do link do e-mail, gravado antes do envio (um reenvio da outbox gera outro, e o anterior deixa de valer).</summary>
    private async Task<string> LinkAsync(Order order, CancellationToken cancellationToken)
    {
        var token = order.IssueLinkToken();
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return token;
    }

    private async Task<(string Url, string Tone)> StoreAsync(CancellationToken cancellationToken)
    {
        var tenant = await tenants.GetByIdAsync(tenantContext.RequiredTenantId, cancellationToken)
            ?? throw new InvalidOperationException("Loja não encontrada.");
        var url = tenant.CustomDomainVerified && !string.IsNullOrEmpty(tenant.CustomDomain)
            ? $"https://{tenant.CustomDomain}"
            : $"https://{tenant.Slug.Value}.{platform.Value.Domain}";
        return (url, ToneOf((await settings.GetAsync(cancellationToken))?.ThemeJson));
    }

    /// <summary><c>romantico</c> é o padrão histórico: muda o tom, nunca some a mensagem.</summary>
    internal static string ToneOf(string? themeJson)
    {
        try
        {
            using var theme = JsonDocument.Parse(string.IsNullOrWhiteSpace(themeJson) ? "{}" : themeJson);
            return theme.RootElement.ValueKind == JsonValueKind.Object
                && theme.RootElement.TryGetProperty("brandTone", out var tone) && tone.ValueKind == JsonValueKind.String
                && Tones.Contains(tone.GetString())
                ? tone.GetString()!
                : "romantico";
        }
        catch (JsonException)
        {
            return "romantico";
        }
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTag();
}
