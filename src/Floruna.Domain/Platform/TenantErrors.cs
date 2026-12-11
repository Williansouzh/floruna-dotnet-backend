using Floruna.SharedKernel;

namespace Floruna.Domain.Platform;

/// <summary>
/// Catálogo de erros do contexto. Um lugar só para código + mensagem:
/// o handler devolve <c>TenantErrors.SlugTaken</c>, sem string solta.
/// </summary>
public static class TenantErrors
{
    public static readonly Error SlugReserved = Error.Conflict("CONFLICT", "Este endereço de loja é reservado.");

    public static readonly Error SlugTaken = Error.Conflict("CONFLICT", "Este endereço de loja já está em uso.");

    public static readonly Error NameInvalid = Error.Validation(
        "VALIDATION_ERROR", "Nome da loja inválido.", ["O nome da loja deve ter entre 2 e 80 caracteres."]);

    public static readonly Error Suspended = Error.Forbidden("FORBIDDEN", "Esta loja está temporariamente suspensa.");

    public static readonly Error NotResolved = Error.Unauthorized("AUTHENTICATION_REQUIRED", "Loja não resolvida.");

    public static readonly Error NotFound = Error.NotFound("NOT_FOUND", "Loja não encontrada.");

    public static readonly Error NotReadyToPublish = Error.Forbidden("FORBIDDEN", "A loja ainda não cumpriu os itens obrigatórios para publicar.");

    public static readonly Error MustSuspendBeforePurge = Error.Conflict("CONFLICT", "Suspenda a loja antes de excluí-la definitivamente.");

    public static readonly Error PurgeNotConfirmed = Error.Conflict("CONFLICT", "Confirmação inválida: informe o slug exato da loja em \"confirm\".");

    public static readonly Error UserNotInTenant = Error.NotFound("NOT_FOUND", "Usuário não encontrado nesta loja.");
}
