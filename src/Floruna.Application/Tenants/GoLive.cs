using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Platform;
using Floruna.Domain.Audit;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;
using Floruna.Domain.Settings;
using Floruna.SharedKernel;

namespace Floruna.Application.Tenants;

/// <summary>Uma exigência do pré-voo; cada uma aponta para onde o lojista a resolve.</summary>
public sealed record GoLiveItem(string Key, string Label, string Hint, string Href, bool Done, bool Required);

/// <param name="Live">Vitrine pública já no ar (loja ativa + publicada).</param>
/// <param name="Ready">Todos os itens obrigatórios cumpridos (pode publicar).</param>
public sealed record GoLiveStatus(bool Live, string? GoLiveAt, bool Ready, IReadOnlyList<GoLiveItem> Items);

/// <summary>
/// Pré-voo: decide, a partir dos DADOS REAIS da loja, se ela está pronta para o cliente. Sempre recomputado,
/// nunca guardado: o checklist não "mente" se o lojista apagar o último produto depois.
/// </summary>
internal sealed class GoLiveEvaluator(IPlatformQueries platform, IPaymentRepository payments, IStoreSettingsRepository settings)
{
    public async Task<GoLiveStatus> EvaluateAsync(Tenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var activeProducts = await platform.CountActiveProductsAsync(cancellationToken);
        var pay = await payments.GetSettingsAsync(cancellationToken);
        var store = await settings.GetAsync(cancellationToken);

        var hasPayment = !string.IsNullOrWhiteSpace(pay?.PixKey) || (pay is { UseMercadoPago: true, MercadoPagoTokenCiphertext: not null });

        GoLiveItem[] items =
        [
            new("identity", "Identidade da loja", "Conclua o assistente de primeiro acesso (nome, cores e capa).", "/admin/aparencia", tenant.OnboardingCompleted, true),
            new("product", "Pelo menos um produto", "Cadastre e ative ao menos um produto para vender.", "/admin/produtos", activeProducts > 0, true),
            new("payment", "Forma de recebimento", "Configure a chave Pix ou conecte o gateway de pagamento.", "/admin/configuracoes", hasPayment, true),

            // Recomendado, não bloqueante: dá para vender só com Pix + e-mail.
            new("contact", "Contato (WhatsApp)", "Informe o WhatsApp da loja para o cliente falar com você.", "/admin/configuracoes", !string.IsNullOrWhiteSpace(store?.WhatsappNumber), false),
        ];

        return new GoLiveStatus(tenant.IsLive(now), TenantResponse.Iso(tenant.GoLiveAt), items.All(i => !i.Required || i.Done), items);
    }
}

/// <summary><c>GET /tenants/me/go-live</c>.</summary>
public sealed record GetGoLiveStatusQuery : IQuery<GoLiveStatus>;

internal sealed class GetGoLiveStatusHandler(ITenantContext context, ITenantRepository tenants, GoLiveEvaluator evaluator, TimeProvider clock)
    : IQueryHandler<GetGoLiveStatusQuery, GoLiveStatus>
{
    public async Task<Result<GoLiveStatus>> Handle(GetGoLiveStatusQuery request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        return tenant is null ? TenantErrors.NotFound : await evaluator.EvaluateAsync(tenant, clock.GetUtcNow(), cancellationToken);
    }
}

/// <summary><c>POST /tenants/me/go-live</c>: publica a vitrine depois do pré-voo. Idempotente.</summary>
public sealed record PublishStoreCommand(AuditActor Actor) : ICommand<GoLiveStatus>;

internal sealed class PublishStoreHandler(
    ITenantContext context, ITenantRepository tenants, GoLiveEvaluator evaluator, IAuditRepository audit, IUnitOfWork unitOfWork,
    ITenantResolver resolver, TimeProvider clock) : ICommandHandler<PublishStoreCommand, GoLiveStatus>
{
    public async Task<Result<GoLiveStatus>> Handle(PublishStoreCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        if (tenant.IsLive(now))
        {
            return await evaluator.EvaluateAsync(tenant, now, cancellationToken);
        }

        var status = await evaluator.EvaluateAsync(tenant, now, cancellationToken);
        if (!status.Ready)
        {
            return TenantErrors.NotReadyToPublish;
        }

        tenant.Publish(now);
        audit.Add(AuditEntry.Record(tenant.Id, TenantAuditActions.Published, request.Actor, "tenant", tenant.Id.ToString(),
            $"Loja \"{tenant.Name}\" publicada (vitrine no ar).", now));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        resolver.Invalidate();
        return await evaluator.EvaluateAsync(tenant, now, cancellationToken);
    }
}

/// <summary><c>DELETE /tenants/me/go-live</c>: volta a rascunho. Idempotente.</summary>
public sealed record UnpublishStoreCommand(AuditActor Actor) : ICommand<GoLiveStatus>;

internal sealed class UnpublishStoreHandler(
    ITenantContext context, ITenantRepository tenants, GoLiveEvaluator evaluator, IAuditRepository audit, IUnitOfWork unitOfWork,
    ITenantResolver resolver, TimeProvider clock) : ICommandHandler<UnpublishStoreCommand, GoLiveStatus>
{
    public async Task<Result<GoLiveStatus>> Handle(UnpublishStoreCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var now = clock.GetUtcNow();
        if (tenant.GoLiveAt is not null)
        {
            tenant.Unpublish();
            audit.Add(AuditEntry.Record(tenant.Id, TenantAuditActions.Unpublished, request.Actor, "tenant", tenant.Id.ToString(),
                $"Loja \"{tenant.Name}\" despublicada (voltou a rascunho).", now));
            await unitOfWork.SaveChangesAsync(cancellationToken);
            resolver.Invalidate();
        }

        return await evaluator.EvaluateAsync(tenant, now, cancellationToken);
    }
}
