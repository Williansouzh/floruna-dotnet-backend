using Floruna.SharedKernel;

namespace Floruna.Domain.Identity;

/// <summary>
/// Catálogo de capabilities do Nest (<c>common/access/capabilities.ts</c>): uma capability é uma DECISÃO DE NEGÓCIO
/// ("pode estornar"), não uma rota. O papel define o conjunto padrão; a concessão por usuário ajusta para mais ou para menos.
/// Os códigos são contrato com o front.
/// </summary>
public static class Capabilities
{
    public const string CatalogManage = "catalog.manage";
    public const string InventoryManage = "inventory.manage";
    public const string InventoryReconcile = "inventory.reconcile";
    public const string OrdersManage = "orders.manage";
    public const string OrdersRefund = "orders.refund";
    public const string ProductionManage = "production.manage";
    public const string QuotesManage = "quotes.manage";
    public const string CommunicationsManage = "communications.manage";
    public const string ChannelManage = "channel.manage";
    public const string IntegrationsManage = "integrations.manage";
    public const string SettingsManage = "settings.manage";
    public const string TeamManage = "team.manage";
    public const string FinanceRead = "finance.read";
    public const string PosOperate = "pos.operate";

    public static readonly IReadOnlyList<(string Code, string Label)> Catalog =
    [
        (CatalogManage, "Gerenciar catálogo, coleções e composições"),
        (InventoryManage, "Gerenciar estoque, lotes e movimentações"),
        (InventoryReconcile, "Solicitar e concluir conferências de estoque"),
        (OrdersManage, "Acompanhar e mover pedidos"),
        (OrdersRefund, "Cancelar pedido com estorno ao cliente"),
        (ProductionManage, "Operar a fila de montagem, consumo e perdas"),
        (QuotesManage, "Orçar e converter pedidos personalizados"),
        (CommunicationsManage, "Editar textos de mensagens e ver o log de entrega"),
        (ChannelManage, "Configurar o canal de WhatsApp"),
        (IntegrationsManage, "Configurar webhooks e integrações"),
        (SettingsManage, "Alterar as configurações da loja"),
        (TeamManage, "Gerenciar a equipe e as permissões"),
        (FinanceRead, "Ver financeiro e relatórios"),
        (PosOperate, "Operar o PDV e o caixa"),
    ];

    public static bool IsKnown(string? code) => code is not null && Catalog.Any(c => c.Code == code);

    /// <summary>Padrão por papel, igual ao acesso de antes: ninguém perde nada com a matriz.</summary>
    public static IReadOnlySet<string> DefaultsFor(string role) => role switch
    {
        Roles.SuperAdmin or Roles.Master => AllCodes(),
        Roles.Manager => AllCodes().Where(c => c != TeamManage).ToHashSet(StringComparer.Ordinal),
        Roles.Cashier => new HashSet<string>(StringComparer.Ordinal) { PosOperate },
        _ => new HashSet<string>(StringComparer.Ordinal),
    };

    /// <summary>Efetivo = padrão do papel + concedido − negado (negar vence o padrão).</summary>
    public static IReadOnlySet<string> Effective(string role, IEnumerable<PermissionGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var effective = DefaultsFor(role).ToHashSet(StringComparer.Ordinal);
        if (role == Roles.SuperAdmin)
        {
            return effective;
        }

        foreach (var grant in grants)
        {
            if (grant.Effect == GrantEffect.Allow)
            {
                effective.Add(grant.Capability);
            }
            else
            {
                effective.Remove(grant.Capability);
            }
        }

        return effective;
    }

    private static HashSet<string> AllCodes() => Catalog.Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
}

public enum GrantEffect
{
    Allow = 0,
    Deny = 1,
}

/// <summary>
/// Ajuste de permissão de UM usuário sobre o padrão do papel. Só existe linha quando alguém decidiu algo
/// (o silêncio é o padrão do papel). Uma decisão por (usuário, capability): decidir de novo sobrescreve.
/// </summary>
public sealed class PermissionGrant : Entity<Guid>, ITenantOwned
{
    private PermissionGrant()
        : base(Guid.Empty)
    {
        Capability = string.Empty;
        Reason = string.Empty;
    }

    private PermissionGrant(TenantId tenantId, StaffUserId userId, string capability, GrantEffect effect, Guid? grantedBy, string reason, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        UserId = userId;
        Capability = capability;
        Effect = effect;
        GrantedBy = grantedBy;
        Reason = reason;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public StaffUserId UserId { get; private set; }

    public string Capability { get; private set; }

    public GrantEffect Effect { get; private set; }

    /// <summary>Quem decidiu; o histórico completo fica na auditoria.</summary>
    public Guid? GrantedBy { get; private set; }

    public string Reason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static PermissionGrant Create(TenantId tenantId, StaffUserId userId, string capability, GrantEffect effect, Guid? grantedBy, string? reason, DateTimeOffset now) =>
        new(tenantId, userId, capability, effect, grantedBy, Truncate(reason), now);

    public void Decide(GrantEffect effect, Guid? grantedBy, string? reason, DateTimeOffset now)
    {
        Effect = effect;
        GrantedBy = grantedBy;
        Reason = Truncate(reason);
        UpdatedAt = now;
    }

    private static string Truncate(string? reason) => (reason ?? string.Empty)[..Math.Min((reason ?? string.Empty).Length, 200)];
}

public interface IPermissionGrantRepository
{
    Task<IReadOnlyList<PermissionGrant>> ListForUserAsync(StaffUserId userId, CancellationToken cancellationToken);

    Task<PermissionGrant?> GetAsync(StaffUserId userId, string capability, CancellationToken cancellationToken);

    void Add(PermissionGrant grant);

    void Remove(PermissionGrant grant);

    Task RemoveAllForUserAsync(StaffUserId userId, CancellationToken cancellationToken);
}

public static class PermissionErrors
{
    public static readonly Error CannotChangeOwn = Error.Forbidden("FORBIDDEN", "Você não pode alterar as próprias permissões.");
    public static readonly Error OwnerKeepsTeamManagement = Error.Forbidden("FORBIDDEN", "O proprietário da loja não pode perder a gestão da equipe.");
    public static readonly Error UnknownCapability = Error.Validation("VALIDATION_ERROR", "Capability inválida.", ["capability inválida"]);
}
