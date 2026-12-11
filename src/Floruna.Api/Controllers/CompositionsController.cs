using Floruna.Application.Compositions;
using Floruna.Application.Messaging;
using Floruna.Domain.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Floruna.Api.Controllers;

public sealed record CompositionLineRequest(string? InventoryItemId, decimal? Quantity, string? Unit, decimal? ExpectedWastePercent, bool? Required, string? FlexibleGroup)
{
    public RecipeLineInput ToInput() => new(InventoryItemId, Quantity, Unit, ExpectedWastePercent, Required, FlexibleGroup);
}

public sealed record CreateCompositionRequest(string? VariantId, IReadOnlyList<CompositionLineRequest>? Lines);

public sealed record UpdateCompositionRequest(int? ExpectedRevision, IReadOnlyList<CompositionLineRequest>? Lines, bool? Archive);

public sealed record PublishCompositionRequest(int? ExpectedRevision);

/// <summary>Receitas (composições) das variações: rascunho editável, versão publicada congelada e revisão otimista.</summary>
[Route(Contracts.ApiVersion.RoutePrefix + "/compositions")]
[Authorize(Roles = Roles.Admins)]
public sealed class CompositionsController(ISender sender) : ApiController
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] PageParameters query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return FromResult(await sender.Send(new ListCompositionsQuery(query.SafePage, query.SafeLimit), cancellationToken), Ok);
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateCompositionRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new CreateCompositionCommand(body.VariantId, body.Lines?.Select(l => l.ToInput()).ToList()), cancellationToken),
            r => StatusCode(StatusCodes.Status201Created, r));
    }

    [HttpGet("variants/{variantId}/published")]
    public async Task<IActionResult> PublishedByVariant(string variantId, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetPublishedCompositionQuery(variantId), cancellationToken), Ok);

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        FromResult(await sender.Send(new GetCompositionQuery(id), cancellationToken), Ok);

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UpdateCompositionRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new UpdateCompositionCommand(id, body.ExpectedRevision, body.Lines?.Select(l => l.ToInput()).ToList(), body.Archive), cancellationToken), Ok);
    }

    [HttpPost("{id:guid}/publish")]
    public async Task<IActionResult> Publish(Guid id, PublishCompositionRequest body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return FromResult(await sender.Send(new PublishCompositionCommand(id, body.ExpectedRevision), cancellationToken), r => StatusCode(StatusCodes.Status201Created, r));
    }
}
