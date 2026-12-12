using Floruna.Api.Contracts;
using Floruna.Application.Abstractions;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Microsoft.AspNetCore.Diagnostics;

namespace Floruna.Api.Infrastructure;

/// <summary>
/// Último recurso: exceção não tratada vira 500 no envelope de erro, sem
/// vazar stack trace. Erro de NEGÓCIO não chega aqui: ele é um Result.
/// </summary>
internal sealed partial class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // Rota de loja chamada sem loja resolvida (sem x-tenant-host ou host desconhecido): erro do cliente,
        // não 500. A persistência continua fail-closed; aqui só se responde como o Nest ("Loja não resolvida").
        if (exception is TenantContextMissingException)
        {
            LogTenantMissing(logger, httpContext.Request.Method, httpContext.Request.Path);
            var notResolved = TenantErrors.NotResolved;
            httpContext.Response.StatusCode = ApiResponses.StatusCodeFor(notResolved.Type);
            await httpContext.Response.WriteAsJsonAsync(ApiResponses.Error(httpContext, notResolved), cancellationToken).ConfigureAwait(false);
            return true;
        }

        // Erros do próprio Kestrel/ASP.NET (corpo grande, JSON malformado) trazem o status certo.
        var status = exception is BadHttpRequestException badRequest
            ? badRequest.StatusCode
            : StatusCodes.Status500InternalServerError;

        if (status >= 500)
        {
            LogUnhandled(logger, exception, httpContext.Request.Method, httpContext.Request.Path);
        }

        var error = new Error(ApiResponses.CodeForStatus(status), ApiResponses.MessageForStatus(status));
        httpContext.Response.StatusCode = status;
        await httpContext.Response.WriteAsJsonAsync(ApiResponses.Error(httpContext, error), cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Exceção não tratada em {Method} {Path}")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rota de loja sem loja resolvida: {Method} {Path}")]
    private static partial void LogTenantMissing(ILogger logger, string method, string path);
}
