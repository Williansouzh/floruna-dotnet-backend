using Floruna.Application.Abstractions;
using Floruna.Application.Messaging;
using Floruna.Application.Tenants;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using FluentValidation;

namespace Floruna.Application.Storefront;

/// <summary>Textos sugeridos para uma campanha sazonal (já aparados nos tamanhos do Nest).</summary>
public sealed record CampaignCopy(string HeroTitle, string HeroSubtitle, string CtaLabel, string AnnouncementText, string CollectionTitle);

public sealed record CampaignCopyInput(string StoreName, string CampaignName);

/// <summary>Gera os textos da campanha por IA (porta; o adaptador chama a API da Anthropic).</summary>
public interface ICampaignCopyGenerator
{
    Task<Result<CampaignCopy>> GenerateAsync(CampaignCopyInput input, CancellationToken cancellationToken);
}

/// <summary><c>POST /campaigns/copy</c>.</summary>
public sealed record GenerateCampaignCopyCommand(string? Name) : ICommand<CampaignCopy>;

internal sealed class GenerateCampaignCopyValidator : AbstractValidator<GenerateCampaignCopyCommand>
{
    public GenerateCampaignCopyValidator() => RuleFor(x => x.Name).NotNull().Length(2, 120).WithMessage("name deve ter entre 2 e 120 caracteres.");
}

internal sealed class GenerateCampaignCopyHandler(ITenantContext context, ITenantRepository tenants, ICampaignCopyGenerator generator)
    : ICommandHandler<GenerateCampaignCopyCommand, CampaignCopy>
{
    public async Task<Result<CampaignCopy>> Handle(GenerateCampaignCopyCommand request, CancellationToken cancellationToken)
    {
        var tenant = await CurrentTenantLoader.LoadAsync(context, tenants, cancellationToken);
        return await generator.GenerateAsync(new CampaignCopyInput(tenant?.Name ?? "a loja", request.Name!), cancellationToken);
    }
}
