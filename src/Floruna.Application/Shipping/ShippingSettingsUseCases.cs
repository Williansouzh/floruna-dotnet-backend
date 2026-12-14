using System.Text.RegularExpressions;
using Floruna.Application.Abstractions;
using Floruna.Application.Catalog;
using Floruna.Application.Messaging;
using Floruna.Domain.Shipping;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Shipping;

public sealed record ShippingPackageView(int? WeightGrams, int? HeightCm, int? WidthCm, int? LengthCm);

public sealed record ShippingSettingsView(
    bool Enabled, string OriginZip, string SenderName, string SenderEmail, string SenderPhone, string SenderDocument,
    string Street, string Number, string Complement, string Neighborhood, string City, string State,
    int ExtraProductionDays, ShippingPackageView DefaultPackage, IReadOnlyList<string> EnabledServices,
    string FallbackMode, string FallbackMessage, string LocalZonePriority, bool NonCommercial, string? UpdatedAt)
{
    /// <summary>Loja que nunca configurou: tudo vazio e desativado (o painel mostra o formulário em branco).</summary>
    public static readonly ShippingSettingsView Blank = new(
        false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
        0, new ShippingPackageView(null, null, null, null), [], ShippingFallbackModes.FlatRate, ShippingSettings.DefaultFallbackMessage, LocalZonePriorities.Both, true, null);

    public static ShippingSettingsView From(ShippingSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(
            s.Enabled, s.OriginZip, s.SenderName, s.SenderEmail, s.SenderPhone, s.SenderDocument, s.Street, s.Number, s.Complement, s.Neighborhood, s.City, s.State,
            s.ExtraProductionDays, new ShippingPackageView(s.DefaultPackage.WeightGrams, s.DefaultPackage.HeightCm, s.DefaultPackage.WidthCm, s.DefaultPackage.LengthCm),
            [.. s.EnabledServices], s.FallbackMode, s.FallbackMessage, s.LocalZonePriority, s.NonCommercial, CatalogMapping.Iso(s.UpdatedAt));
    }
}

/// <summary><c>readiness</c> lista o que falta para ativar (vazio = pronta).</summary>
public sealed record ShippingSettingsResponse(ShippingSettingsView Settings, IReadOnlyList<string> Readiness);

public sealed record GetShippingSettingsQuery : IQuery<ShippingSettingsResponse>;

public sealed record SaveShippingSettingsCommand(
    bool? Enabled, string? OriginZip, string? SenderName, string? SenderEmail, string? SenderPhone, string? SenderDocument,
    string? Street, string? Number, string? Complement, string? Neighborhood, string? City, string? State,
    int? ExtraProductionDays, ShippingPackageView? DefaultPackage, IReadOnlyList<string>? EnabledServices,
    string? FallbackMode, string? FallbackMessage, string? LocalZonePriority, bool? NonCommercial = null) : ICommand<ShippingSettingsResponse>;

internal sealed partial class SaveShippingSettingsValidator : AbstractValidator<SaveShippingSettingsCommand>
{
    public SaveShippingSettingsValidator()
    {
        RuleFor(x => x.Enabled).NotNull().WithMessage("Informe se o frete está ativo.");
        RuleFor(x => x.OriginZip).Must(v => string.IsNullOrWhiteSpace(v) || Digits8().IsMatch(TaxDocument.Digits(v)))
            .WithMessage("CEP de origem inválido: use o formato 00000-000.");
        RuleFor(x => x.SenderName).MaximumLength(120);
        RuleFor(x => x.SenderEmail).MaximumLength(160).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.SenderEmail)).WithMessage("E-mail do remetente inválido.");
        RuleFor(x => x.SenderPhone).Must(v => string.IsNullOrWhiteSpace(v) || TaxDocument.Digits(v).Length is >= 10 and <= 13)
            .WithMessage("Telefone do remetente inválido: use DDD + número.");
        RuleFor(x => x.Street).MaximumLength(200);
        RuleFor(x => x.Number).MaximumLength(30);
        RuleFor(x => x.Complement).MaximumLength(120);
        RuleFor(x => x.Neighborhood).MaximumLength(120);
        RuleFor(x => x.City).MaximumLength(120);
        RuleFor(x => x.State).Matches("^[A-Za-z]{2}$").When(x => !string.IsNullOrWhiteSpace(x.State)).WithMessage("UF deve ter duas letras.");
        RuleFor(x => x.ExtraProductionDays).InclusiveBetween(0, ShippingSettings.MaxExtraProductionDays).When(x => x.ExtraProductionDays is not null)
            .WithMessage($"O prazo adicional de produção vai de 0 a {ShippingSettings.MaxExtraProductionDays} dias úteis.");
        RuleFor(x => x.FallbackMode).Must(v => v is null || ShippingFallbackModes.All.Contains(v))
            .WithMessage("fallbackMode deve ser um de: " + string.Join(", ", ShippingFallbackModes.All));
        RuleFor(x => x.FallbackMessage).MaximumLength(280);
        RuleFor(x => x.LocalZonePriority).Must(v => v is null || LocalZonePriorities.All.Contains(v))
            .WithMessage("localZonePriority deve ser um de: " + string.Join(", ", LocalZonePriorities.All));
        RuleFor(x => x.EnabledServices).Must(v => v is null || v.Count <= 30).WithMessage("No máximo 30 serviços habilitados.");
        RuleForEach(x => x.EnabledServices).Matches(@"^\d{1,6}$").WithMessage("Serviço inválido.");
    }

    [GeneratedRegex(@"^\d{8}$")]
    private static partial Regex Digits8();
}

internal sealed class ShippingSettingsHandlers(IShippingSettingsRepository repository, ITenantContext tenantContext, IUnitOfWork unitOfWork, TimeProvider clock)
    : IQueryHandler<GetShippingSettingsQuery, ShippingSettingsResponse>,
      ICommandHandler<SaveShippingSettingsCommand, ShippingSettingsResponse>
{
    public async Task<Result<ShippingSettingsResponse>> Handle(GetShippingSettingsQuery request, CancellationToken cancellationToken)
    {
        var settings = await repository.GetAsync(cancellationToken);
        return settings is null
            ? new ShippingSettingsResponse(ShippingSettingsView.Blank, ShippingSettings.CreateEmpty(tenantContext.RequiredTenantId, clock.GetUtcNow()).Readiness())
            : new ShippingSettingsResponse(ShippingSettingsView.From(settings), settings.Readiness());
    }

    public async Task<Result<ShippingSettingsResponse>> Handle(SaveShippingSettingsCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var existing = await repository.GetAsync(cancellationToken);
        var settings = existing ?? ShippingSettings.CreateEmpty(tenantContext.RequiredTenantId, now);
        var package = request.DefaultPackage;

        // PUT completo: a tela manda o formulário inteiro; campo ausente vira vazio, nunca "mantém o antigo".
        var input = new ShippingSettingsInput(
            request.Enabled!.Value,
            TaxDocument.Digits(request.OriginZip),
            request.SenderName ?? string.Empty,
            request.SenderEmail ?? string.Empty,
            request.SenderPhone ?? string.Empty,
            TaxDocument.Digits(request.SenderDocument),
            request.Street ?? string.Empty,
            request.Number ?? string.Empty,
            request.Complement ?? string.Empty,
            request.Neighborhood ?? string.Empty,
            request.City ?? string.Empty,
            request.State ?? string.Empty,
            request.ExtraProductionDays ?? 0,
            package is null ? ShippingPackage.Empty : new ShippingPackage(package.WeightGrams, package.HeightCm, package.WidthCm, package.LengthCm),
            request.EnabledServices ?? [],
            request.FallbackMode ?? ShippingFallbackModes.FlatRate,
            request.FallbackMessage ?? string.Empty,
            request.LocalZonePriority ?? LocalZonePriorities.Both,
            request.NonCommercial ?? existing?.NonCommercial ?? true);

        var applied = settings.Apply(input, now);
        if (applied.IsFailure && applied.Error.Code != ShippingErrors.IncompleteCode)
        {
            return applied.Error;
        }

        if (existing is null)
        {
            repository.Add(settings);
        }

        // Ativar com cadastro incompleto grava a configuração desativada e recusa (mesmo comportamento do perfil fiscal).
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return applied.IsFailure ? applied.Error : new ShippingSettingsResponse(ShippingSettingsView.From(settings), settings.Readiness());
    }
}
