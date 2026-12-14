using System.Collections.Concurrent;
using Floruna.Application.Abstractions;
using Floruna.Application.Payments;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Application.Shipping;

/// <summary>
/// Chamadas ao Melhor Envio em nome da loja: entrega um token de acesso válido (renovando quando preciso) e repete UMA vez se o
/// serviço recusar o token antes do vencimento. Compartilhada pela cotação e pelas etiquetas.
/// </summary>
internal sealed class MelhorEnvioSession(
    IMelhorEnvioClient client,
    IShippingConnectionRepository connections,
    ISecretProtector secrets,
    ITenantContext tenantContext,
    IUnitOfWork unitOfWork,
    TimeProvider clock)
{
    /// <summary>Renova com folga: um token que vence no meio da cotação do checkout não pode derrubar a venda.</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromDays(1);

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RefreshLocks = new();

    /// <summary>Roda <paramref name="call"/> com o token da loja. Acesso revogado vira <see cref="ShippingConnectionErrors.NotConnected"/>.</summary>
    public async Task<Result<T>> CallAsync<T>(ShippingConnection connection, Func<string, Task<Result<T>>> call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var token = await AccessTokenAsync(connection, forceRefresh: false, cancellationToken);
        if (token.IsFailure)
        {
            return token.Error;
        }

        var result = await call(token.Value);
        if (result.IsFailure && result.Error.Type == ErrorType.Unauthorized)
        {
            // Token recusado antes do vencimento: renova uma vez e repete.
            token = await AccessTokenAsync(connection, forceRefresh: true, cancellationToken);
            if (token.IsFailure)
            {
                return token.Error;
            }

            result = await call(token.Value);
        }

        return result;
    }

    /// <summary>Igual a <see cref="CallAsync{T}"/> para chamadas sem retorno.</summary>
    public async Task<Result> ExecuteAsync(ShippingConnection connection, Func<string, Task<Result>> call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = await CallAsync<bool>(
            connection,
            async token =>
            {
                var inner = await call(token);
                return inner.IsSuccess ? Result.Success(true) : Result.Failure<bool>(inner.Error);
            },
            cancellationToken);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    private async Task<Result<string>> AccessTokenAsync(ShippingConnection connection, bool forceRefresh, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.RequiredTenantId;
        var now = clock.GetUtcNow();
        if (!connection.IsUsable)
        {
            return ShippingConnectionErrors.NotConnected;
        }

        if (!forceRefresh && connection.AccessExpiresAt - RefreshMargin > now && secrets.Unprotect(connection.AccessTokenEncrypted, ShippingSecretContexts.AccessToken(tenantId)) is { } current)
        {
            return current;
        }

        // Uma renovação por loja de cada vez: duas requisições simultâneas não gastam o mesmo refresh token duas vezes.
        var seen = connection.AccessTokenEncrypted;
        var gate = RefreshLocks.GetOrAdd(tenantId.Value, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Quem esperou na fila relê a linha: se outra requisição já renovou, usa o token novo em vez de gastar o refresh de novo.
            await connections.ReloadAsync(connection, cancellationToken);
            if (connection.IsUsable && connection.AccessTokenEncrypted != seen
                && secrets.Unprotect(connection.AccessTokenEncrypted, ShippingSecretContexts.AccessToken(tenantId)) is { } renewed)
            {
                return renewed;
            }

            var refreshToken = secrets.Unprotect(connection.RefreshTokenEncrypted, ShippingSecretContexts.RefreshToken(tenantId));
            if (refreshToken is null || connection.RefreshExpiresAt <= now)
            {
                connection.MarkNeedsReauth(now);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                return ShippingConnectionErrors.NotConnected;
            }

            var refreshed = await client.RefreshAsync(refreshToken, cancellationToken);
            if (refreshed.IsFailure)
            {
                if (refreshed.Error.Type == ErrorType.Unauthorized)
                {
                    // A loja revogou o acesso: não adianta tentar de novo, só reautorizando.
                    connection.MarkNeedsReauth(now);
                    await unitOfWork.SaveChangesAsync(cancellationToken);
                    return ShippingConnectionErrors.NotConnected;
                }

                return refreshed.Error;
            }

            var tokens = refreshed.Value;
            connection.Rotate(
                secrets.Protect(tokens.AccessToken, ShippingSecretContexts.AccessToken(tenantId)),
                secrets.Protect(tokens.RefreshToken, ShippingSecretContexts.RefreshToken(tenantId)),
                tokens.AccessExpiresAt, tokens.RefreshExpiresAt, now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return tokens.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }
}
