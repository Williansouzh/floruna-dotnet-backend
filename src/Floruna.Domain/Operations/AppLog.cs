using Floruna.SharedKernel;

namespace Floruna.Domain.Operations;

/// <summary>Só o que pede atenção vai para o banco; informação e depuração ficam no stdout.</summary>
public static class AppLogLevels
{
    public const string Warn = "warn";
    public const string Error = "error";
    public const string Fatal = "fatal";

    public static readonly IReadOnlyList<string> All = [Warn, Error, Fatal];

    /// <summary>Retenção curta: é ferramenta de depuração, não arquivo histórico.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);
}

/// <summary>
/// Aviso ou erro da API, para o superadmin ler sem abrir SSH na VPS. NÃO é de uma loja de propósito: a tela é da
/// plataforma e vê todas. A loja de origem fica gravada como texto (<see cref="TenantSlug"/>), não como chave.
/// </summary>
public sealed class AppLog : Entity<Guid>
{
    public const int MaxMessage = 2_000;
    public const int MaxStack = 8_000;

    private AppLog()
        : base(Guid.Empty)
    {
        Level = AppLogLevels.Warn;
        Context = Message = Stack = TenantSlug = RequestId = string.Empty;
    }

    private AppLog(string level, string context, string message, string stack, string tenantSlug, string requestId, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        Level = level;
        Context = context;
        Message = Truncate(message, MaxMessage);
        Stack = Truncate(stack, MaxStack);
        TenantSlug = tenantSlug;
        RequestId = requestId;
        CreatedAt = now;
    }

    public string Level { get; private set; }

    /// <summary>Categoria do logger (ex.: <c>Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware</c>).</summary>
    public string Context { get; private set; }

    public string Message { get; private set; }

    public string Stack { get; private set; }

    /// <summary>Loja ativa no momento do log; vazio em requisição de plataforma ou job.</summary>
    public string TenantSlug { get; private set; }

    public string RequestId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static AppLog Record(string level, string? context, string? message, string? stack, string? tenantSlug, string? requestId, DateTimeOffset now) =>
        new(level, context ?? string.Empty, message ?? string.Empty, stack ?? string.Empty, tenantSlug ?? string.Empty, requestId ?? string.Empty, now);

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] + "…" : value;
}
