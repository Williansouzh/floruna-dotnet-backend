using Floruna.Application.Messaging;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Floruna.Application.Abstractions;
using FluentValidation;

namespace Floruna.Application.Tenants;

public sealed record StoreCopyInput(string StoreName, string? Personality, IReadOnlyList<string> Occasions, string? Goal, string Region);

public sealed record StoreCopy(string HeroTitle, string HeroSubtitle, string Tagline);

/// <summary>Gera os textos do banner da vitrine por IA (porta; o adaptador chama a API da Anthropic).</summary>
public interface IStoreCopyGenerator
{
    /// <summary>Só existe quando a plataforma tem a credencial configurada (o wizard esconde o botão sem ela).</summary>
    bool Enabled { get; }

    Task<Result<StoreCopy>> GenerateAsync(StoreCopyInput input, CancellationToken cancellationToken);
}

/// <summary>Valores aceitos do perfil de onboarding (mesmos do Nest).</summary>
public static class StoreProfileOptions
{
    public static readonly string[] Personalities = ["romantica", "sofisticada", "natural", "moderna", "vibrante"];

    public static readonly string[] Occasions = ["diaADia", "casamentos", "presentes", "corporativo"];

    public static readonly string[] Goals = ["venderEntregar", "vitrineWhatsapp", "agendaEventos"];
}

/// <summary>Perfil recebido do painel. Tudo opcional.</summary>
public sealed record StoreProfileInput(string? Personality, IReadOnlyList<string>? Occasions, string? Goal, string? Region);

internal sealed class StoreProfileInputValidator : AbstractValidator<StoreProfileInput>
{
    public StoreProfileInputValidator()
    {
        RuleFor(x => x.Personality).Must(v => v is null || StoreProfileOptions.Personalities.Contains(v)).WithMessage("profile.personality inválida.");
        RuleFor(x => x.Goal).Must(v => v is null || StoreProfileOptions.Goals.Contains(v)).WithMessage("profile.goal inválido.");
        RuleFor(x => x.Region).MaximumLength(120).WithMessage("profile.region deve ter no máximo 120 caracteres.");
        RuleFor(x => x.Occasions).Must(v => v is null || v.All(StoreProfileOptions.Occasions.Contains)).WithMessage("profile.occasions inválido.");
    }
}

/// <summary><c>POST /tenants/me/onboarding/copy</c>.</summary>
public sealed record GenerateOnboardingCopyCommand(StoreProfileInput Profile) : ICommand<StoreCopy>;

internal sealed class GenerateOnboardingCopyValidator : AbstractValidator<GenerateOnboardingCopyCommand>
{
    public GenerateOnboardingCopyValidator() => RuleFor(x => x.Profile).SetValidator(new StoreProfileInputValidator());
}

internal sealed class GenerateOnboardingCopyHandler(ITenantContext context, ITenantRepository tenants, IStoreCopyGenerator generator)
    : ICommandHandler<GenerateOnboardingCopyCommand, StoreCopy>
{
    public async Task<Result<StoreCopy>> Handle(GenerateOnboardingCopyCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        if (tenant is null)
        {
            return TenantErrors.NotFound;
        }

        var p = request.Profile;
        return await generator.GenerateAsync(
            new StoreCopyInput(tenant.Name, p.Personality, p.Occasions ?? [], p.Goal, p.Region ?? string.Empty),
            cancellationToken);
    }
}
