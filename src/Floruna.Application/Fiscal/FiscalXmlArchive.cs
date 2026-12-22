using System.Globalization;
using System.IO.Compression;
using System.Text;
using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Outbox;
using Floruna.Domain.Fiscal;
using Floruna.SharedKernel;

namespace Floruna.Application.Fiscal;

/// <summary>Arquivo pronto para baixar (o cliente da API só fala JSON, então o conteúdo vai em base64).</summary>
public sealed record FiscalFileResponse(string FileName, string Mime, string ContentBase64);

/// <summary>Nota de um mês, com o XML guardado (null = o provedor ainda não o entregou).</summary>
public sealed record FiscalArchiveRow(string Chave, string? Xml, bool Cancelled, string? CancellationXml);

/// <summary>XML da última nota de um pedido.</summary>
public sealed record GetFiscalXmlQuery(string OrderId) : IQuery<FiscalFileResponse>;

/// <summary>PDF da nota do pedido, buscado no provedor na hora (o link dele exige a chave da plataforma).</summary>
public sealed record GetFiscalDanfeQuery(string OrderId) : IQuery<FiscalFileResponse>;

/// <summary>Todos os XMLs do mês (<c>yyyy-MM</c>, no fuso da loja) num zip: é o que a contabilidade pede.</summary>
public sealed record ExportFiscalXmlQuery(string? Month) : IQuery<FiscalFileResponse>;

/// <summary>
/// Nota autorizada: busca o XML no provedor e guarda a nossa cópia (a lei manda guardar por 5 anos, e trocar de provedor não pode
/// custar o arquivo). Fica fora da emissão porque a nota já saiu: se o download falhar, só ele se repete, nunca a emissão.
/// </summary>
internal sealed class StoreFiscalXmlHandler(IFiscalRepository repository, IFiscalProvider provider, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : INotificationHandler<DomainEventNotification<FiscalNoteAuthorized>>
{
    public async Task Handle(DomainEventNotification<FiscalNoteAuthorized> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var note = notification.Event;
        if (await repository.HasXmlAsync(note.Chave, cancellationToken))
        {
            return;
        }

        var xml = await provider.GetXmlAsync(note.ProviderId, cancellationToken);
        if (xml.IsFailure)
        {
            throw new InvalidOperationException(xml.Error.Message);
        }

        // Guardar o XML de outra nota seria pior que não guardar nenhum.
        if (note.Chave.Length == 0 || !xml.Value.Contains(note.Chave, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("O XML devolvido pelo provedor não é o da nota autorizada.");
        }

        repository.Add(FiscalXml.Create(tenantContext.RequiredTenantId, note.OrderId, note.Chave, xml.Value, note.AuthorizedAt, clock.GetUtcNow()));
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// Nota cancelada: guarda o XML do evento, sem o qual a contabilidade não comprova o cancelamento. Se o XML da nota ainda não chegou,
/// falha de propósito: a fila repete depois que ele chegar.
/// </summary>
internal sealed class StoreFiscalCancellationHandler(IFiscalRepository repository, IFiscalProvider provider, IUnitOfWork unitOfWork)
    : INotificationHandler<DomainEventNotification<FiscalNoteCancelled>>
{
    public async Task Handle(DomainEventNotification<FiscalNoteCancelled> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var note = notification.Event;
        var stored = await repository.XmlOfAsync(note.Chave, cancellationToken)
            ?? throw new InvalidOperationException("O XML da nota cancelada ainda não foi guardado.");
        if (stored.CancellationXml is not null)
        {
            return;
        }

        var xml = await provider.GetCancellationXmlAsync(note.ProviderId, cancellationToken);
        if (xml.IsFailure)
        {
            throw new InvalidOperationException(xml.Error.Message);
        }

        if (!xml.Value.Contains(note.Chave, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("O XML de cancelamento devolvido pelo provedor é de outra nota.");
        }

        stored.AttachCancellation(xml.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

internal sealed class FiscalXmlHandlers(IFiscalRepository repository, IFiscalProvider provider, ITenantContext tenantContext)
    : IQueryHandler<GetFiscalXmlQuery, FiscalFileResponse>,
      IQueryHandler<GetFiscalDanfeQuery, FiscalFileResponse>,
      IQueryHandler<ExportFiscalXmlQuery, FiscalFileResponse>
{
    public async Task<Result<FiscalFileResponse>> Handle(GetFiscalDanfeQuery request, CancellationToken cancellationToken)
    {
        var document = Guid.TryParse(request.OrderId, out var orderId) ? await repository.GetDocumentAsync(orderId, cancellationToken) : null;
        if (document is not { Status: FiscalStatuses.Autorizada, ProviderId.Length: > 0 })
        {
            return FiscalErrors.DanfeUnavailable;
        }

        var pdf = await provider.GetDanfeAsync(document.ProviderId, cancellationToken);
        return pdf.IsFailure ? pdf.Error : new FiscalFileResponse($"{document.Chave}-danfe.pdf", "application/pdf", Convert.ToBase64String(pdf.Value));
    }

    public async Task<Result<FiscalFileResponse>> Handle(GetFiscalXmlQuery request, CancellationToken cancellationToken) =>
        Guid.TryParse(request.OrderId, out var orderId) && await repository.LatestXmlAsync(orderId, cancellationToken) is { } stored
            ? new FiscalFileResponse($"{stored.Chave}-procNFe.xml", "application/xml", Convert.ToBase64String(Encoding.UTF8.GetBytes(stored.Xml)))
            : FiscalErrors.XmlNotStored;

    public async Task<Result<FiscalFileResponse>> Handle(ExportFiscalXmlQuery request, CancellationToken cancellationToken)
    {
        if (!DateTime.TryParseExact(request.Month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first))
        {
            return FiscalErrors.InvalidMonth;
        }

        var zone = tenantContext.Tenant?.TimeZoneInfo ?? TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        DateTimeOffset Start(DateTime local) => new(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
        var rows = await repository.ArchiveAsync(Start(first), Start(first.AddMonths(1)), cancellationToken);
        if (rows.Count == 0)
        {
            return FiscalErrors.NoNotesInMonth;
        }

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var row in rows.Where(r => r.Xml is not null))
            {
                await WriteAsync(zip, $"{(row.Cancelled ? "canceladas/" : string.Empty)}{row.Chave}-procNFe.xml", row.Xml!, cancellationToken);
            }

            foreach (var row in rows.Where(r => r.CancellationXml is not null))
            {
                await WriteAsync(zip, $"canceladas/{row.Chave}-procEventoNFe.xml", row.CancellationXml!, cancellationToken);
            }

            // Um zip incompleto não pode parecer completo para o contador.
            var missing = rows.Where(r => r.Xml is null).Select(r => r.Chave)
                .Concat(rows.Where(r => r.Cancelled && r.CancellationXml is null).Select(r => $"{r.Chave} (evento de cancelamento)")).ToList();
            if (missing.Count > 0)
            {
                await WriteAsync(zip, "FALTANDO.txt", "XMLs ainda não recebidos do provedor:\n" + string.Join('\n', missing) + "\n", cancellationToken);
            }
        }

        return new FiscalFileResponse($"notas-fiscais-{request.Month}.zip", "application/zip", Convert.ToBase64String(buffer.ToArray()));
    }

    private static async Task WriteAsync(ZipArchive zip, string name, string content, CancellationToken cancellationToken)
    {
        await using var entry = await zip.CreateEntry(name, CompressionLevel.Optimal).OpenAsync(cancellationToken);
        await entry.WriteAsync(Encoding.UTF8.GetBytes(content), cancellationToken);
    }
}
