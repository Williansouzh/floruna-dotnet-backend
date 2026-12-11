namespace Floruna.Domain.Platform;

/// <summary>Ações de auditoria do ciclo de vida da loja (mesmos nomes do Nest).</summary>
public static class TenantAuditActions
{
    public const string Published = "tenant.published";
    public const string Unpublished = "tenant.unpublished";
    public const string PlanChanged = "tenant.plan_changed";
}
