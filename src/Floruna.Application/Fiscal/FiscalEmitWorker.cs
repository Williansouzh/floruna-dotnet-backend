using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Application.Payments;
using Floruna.Domain.Fiscal;
using Floruna.Domain.Ordering;
using Floruna.Domain.Payments;
using Floruna.Domain.Platform;

namespace Floruna.Application.Fiscal;

/// <summary>
/// Consome a fila de emissão (<see cref="FiscalEmitRequested"/>): chama o provedor e leva o documento de pendente para autorizado
/// ou rejeitado. Falha, recusa e "ainda processando" gravam o estado e relançam, para a outbox tentar de novo com backoff e, esgotadas
/// as tentativas, mandar a mensagem para a fila de mortas (como o Nest: o documento fica <c>rejeitada</c> até alguém usar o retry).
/// </summary>
internal sealed class FiscalEmitHandler(
    IFiscalRepository repository, IOrderRepository orders, IFiscalProvider provider, ISecretProtector secrets, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : INotificationHandler<DomainEventNotification<FiscalEmitRequested>>
{
    public const string ProcessingMarker = "FISCAL_PROCESSING";

    public async Task Handle(DomainEventNotification<FiscalEmitRequested> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var document = await repository.GetDocumentAsync(notification.Event.OrderId, cancellationToken);
        // Já autorizado (a mensagem voltou depois de um sucesso) ou cancelado: nada a emitir.
        if (document is not { NeedsEmission: true })
        {
            return;
        }

        var profile = await repository.GetProfileAsync(cancellationToken);
        var allowed = PlanCatalog.For(tenantContext.Tenant?.EffectivePlan ?? TenantPlan.Free).Allows(PlanFeature.Fiscal);
        if (!allowed || profile is not { IsOperational: true })
        {
            await FailAsync(document, "Perfil fiscal não está habilitado para transmissão.", cancellationToken);
            return;
        }

        var readiness = profile.Readiness(await repository.CountIncompleteActiveProductsAsync(cancellationToken));
        if (readiness.Count > 0)
        {
            await FailAsync(document, $"Perfil fiscal inválido: {string.Join("; ", readiness)}", cancellationToken);
            return;
        }

        var order = await orders.GetAsync(new OrderId(document.OrderId), cancellationToken);
        if (order is null)
        {
            await FailAsync(document, "Pedido referenciado pela outbox não existe.", cancellationToken);
            return;
        }

        var fiscalOf = await repository.ProductFiscalAsync([.. order.Items.Select(i => i.ProductId.Value).Distinct()], cancellationToken);
        var missing = order.Items.FirstOrDefault(i => !fiscalOf.ContainsKey(i.ProductId.Value));
        if (missing is not null)
        {
            await FailAsync(document, $"Produto fiscal não encontrado: {missing.Name}.", cancellationToken);
            return;
        }

        var tenantId = tenantContext.RequiredTenantId;
        string? Open(string field, string sealedValue) => secrets.Unprotect(sealedValue, FiscalSecretContexts.Field(tenantId, field));
        var certificate = Open("certificateA1", profile.CertificateA1);
        var password = Open("certificatePassword", profile.CertificatePassword);
        var csc = Open("csc", profile.Csc);
        if (certificate is null || password is null || csc is null)
        {
            await FailAsync(document, "Segredo fiscal ilegível: salve o perfil fiscal de novo.", cancellationToken);
            return;
        }

        var request = new FiscalEmitRequest(
            $"order:{order.Id.Value}",
            profile.Environment,
            document.DocType,
            new FiscalIssuer(
                profile.Cnpj, profile.RazaoSocial, profile.InscricaoEstadual, profile.Regime,
                new FiscalAddress(profile.Street, profile.Number, profile.Complement, profile.Neighborhood, profile.City, profile.State, profile.ZipCode),
                certificate, password, csc, profile.CscId),
            new FiscalOrderPayload(
                order.Id.Value.ToString(), order.SubtotalCents, order.DiscountCents, order.TotalCents, document.BuyerCnpj,
                [.. order.Items.Select(i => Line(i, fiscalOf[i.ProductId.Value]))]));

        var emitted = await provider.EmitAsync(request, cancellationToken);
        if (emitted.IsFailure)
        {
            await FailAsync(document, emitted.Error.Message, cancellationToken);
            return;
        }

        var result = emitted.Value;
        var now = clock.GetUtcNow();
        switch (result.Status)
        {
            case "authorized":
                document.Authorize(result.Id, result.Chave, result.Numero, result.Serie, result.Protocolo, result.DanfeUrl, result.XmlUrl, now);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                break;
            case "processing":
                document.AwaitProvider(result.Id, now);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                throw new InvalidOperationException(ProcessingMarker);
            case "rejected":
                await FailAsync(document, string.IsNullOrWhiteSpace(result.Message) ? "Documento rejeitado pelo provedor." : result.Message, cancellationToken);
                break;
            default:
                // O Nest tratava qualquer outro status como autorizado; aqui não se inventa sucesso.
                await FailAsync(document, $"Resposta do provedor com status desconhecido: {result.Status}.", cancellationToken);
                break;
        }
    }

    private static FiscalLine Line(OrderItem item, Domain.Catalog.ProductFiscal fiscal) => new(
        item.ProductId.Value.ToString(), item.Name, item.Quantity, item.UnitPriceCents,
        fiscal.Ncm, fiscal.Cest, fiscal.Origem, fiscal.Cfop, fiscal.Csosn, fiscal.Cst, fiscal.Unidade);

    private async Task FailAsync(FiscalDocument document, string message, CancellationToken cancellationToken)
    {
        document.Reject(message, clock.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        throw new InvalidOperationException(message.Length > FiscalDocument.MaxError ? message[..FiscalDocument.MaxError] : message);
    }
}

/// <summary>
/// Pedido pago, loja com perfil operacional: pede a emissão sozinho (como o Nest faz ao aprovar o pagamento). Sem perfil, nada acontece.
/// A venda no balcão pede a emissão na própria venda (<c>fiscal</c>/<c>pdvFiscalDefault</c>, ver <c>PlacePosSaleHandler</c>).
/// </summary>
internal sealed class FiscalAutoRequestHandler(
    IFiscalRepository repository, IOrderRepository orders, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : INotificationHandler<DomainEventNotification<PaymentConfirmed>>
{
    public async Task Handle(DomainEventNotification<PaymentConfirmed> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!PlanCatalog.For(tenantContext.Tenant?.EffectivePlan ?? TenantPlan.Free).Allows(PlanFeature.Fiscal))
        {
            return;
        }

        var profile = await repository.GetProfileAsync(cancellationToken);
        if (profile is not { IsOperational: true })
        {
            return;
        }

        var order = await orders.GetAsync(notification.Event.OrderId, cancellationToken);
        if (order is not { PaymentStatus: "approved" })
        {
            return;
        }

        var now = clock.GetUtcNow();
        var document = await repository.GetDocumentAsync(order.Id.Value, cancellationToken);
        if (document is null)
        {
            document = FiscalDocument.CreateFor(tenantContext.RequiredTenantId, order.Id.Value, now);
            repository.Add(document);
        }

        if (document.Request(profile.DocTypeDefault, document.BuyerCnpj, now))
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
