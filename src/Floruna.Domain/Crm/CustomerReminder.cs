using Floruna.SharedKernel;

namespace Floruna.Domain.Crm;

/// <summary>
/// Lembrete de data especial de um cliente (aniversário, casamento...): a florista liga antes da data.
/// Anual por padrão: concluir empurra para o ano seguinte; o avulso é desativado.
/// </summary>
public sealed class CustomerReminder : Entity<Guid>, ITenantOwned
{
    public static readonly IReadOnlyList<string> Occasions = ["aniversario", "casamento", "namoro", "maes", "outra"];

    private CustomerReminder()
        : base(Guid.Empty)
    {
        CustomerEmail = CustomerName = CustomerPhone = Occasion = Notes = string.Empty;
    }

    private CustomerReminder(TenantId tenantId, string email, string name, string phone, string occasion, DateTimeOffset nextDate, bool yearly, string notes, DateTimeOffset now)
        : base(Guid.CreateVersion7())
    {
        TenantId = tenantId;
        CustomerEmail = email.Trim().ToLowerInvariant();
        CustomerName = name.Trim();
        CustomerPhone = phone;
        Occasion = occasion;
        NextDate = nextDate;
        Yearly = yearly;
        Notes = notes;
        Active = true;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public TenantId TenantId { get; private set; }

    public string CustomerEmail { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerPhone { get; private set; }

    public string Occasion { get; private set; }

    public DateTimeOffset NextDate { get; private set; }

    public bool Yearly { get; private set; }

    public string Notes { get; private set; }

    public bool Active { get; private set; }

    /// <summary>A ocorrência (data) para a qual o lembrete por e-mail já foi tratado: um e-mail por data (marcado pela régua com UPDATE condicional).</summary>
    public DateTimeOffset? RemindedFor { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<CustomerReminder> Create(
        TenantId tenantId, string email, string name, string phone, string occasion, DateTimeOffset nextDate, bool yearly, string notes, DateTimeOffset now) =>
        !Occasions.Contains(occasion)
            ? Error.Validation("VALIDATION_ERROR", "occasion deve ser um de: " + string.Join(", ", Occasions))
            : new CustomerReminder(tenantId, email, name, phone, occasion, nextDate, yearly, notes, now);

    /// <summary>Contato feito. Anual: próxima ocorrência no ano seguinte (nunca no passado). Avulso: sai da lista.</summary>
    public void Complete(DateTimeOffset now)
    {
        if (Yearly)
        {
            var years = Math.Max(NextDate.Year + 1, now.Year + 1) - NextDate.Year;
            NextDate = NextDate.AddYears(years);
        }
        else
        {
            Active = false;
        }

        UpdatedAt = now;
    }
}
