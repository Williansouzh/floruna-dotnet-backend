using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Infrastructure;

/// <summary>
/// Resposta CSV em streaming: não é <c>ObjectResult</c>, então o envelope <c>{data,meta}</c> não se aplica
/// (o arquivo vai cru, como no Nest). Cada linha é gravada e descarregada conforme é produzida.
/// </summary>
internal sealed class CsvStreamResult(IAsyncEnumerable<string> lines, string fileName) : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/csv; charset=utf-8";
        response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        var ct = context.HttpContext.RequestAborted;
        await foreach (var line in lines.WithCancellation(ct))
        {
            await response.Body.WriteAsync(Encoding.UTF8.GetBytes(line), ct);
        }
    }
}
