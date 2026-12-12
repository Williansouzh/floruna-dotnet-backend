using System.Net;
using System.Net.Http.Json;
using System.Text;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Storefront;
using Floruna.Infrastructure.Platform;
using Floruna.Infrastructure.Storefront;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Floruna.Api.IntegrationTests;

/// <summary><c>POST /campaigns/copy</c>: textos de campanha por IA. O provedor é falso; o adaptador real roda contra um handler HTTP falso.</summary>
[Collection(ApiCollection.Name)]
public sealed class CampaignCopyTests(FlorunaApiFactory factory)
{
    private FakeCampaignCopyGenerator Ai => factory.Services.GetRequiredService<FakeCampaignCopyGenerator>();

    [Fact]
    public async Task An_admin_gets_the_copy_for_the_campaign_name_with_the_store_name()
    {
        var store = await StoreKit.CreateAsync(factory);
        Ai.Unavailable = false;
        var response = await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Dia das Mães 2026" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        body.Data().GetProperty("heroTitle").GetString().ShouldBe("Título");
        body.Data().GetProperty("ctaLabel").GetString().ShouldBe("Ver presentes");
        body.Data().GetProperty("announcementText").GetString().ShouldBe("Faixa");
        body.Data().GetProperty("collectionTitle").GetString().ShouldBe("Coleção");
        body.Data().GetProperty("heroSubtitle").GetString().ShouldBe("Subtítulo");
        Ai.Calls.ShouldContain(c => c.CampaignName == "Dia das Mães 2026" && c.StoreName.Length > 0);
    }

    [Fact]
    public async Task Without_a_platform_credential_the_route_answers_503()
    {
        var store = await StoreKit.CreateAsync(factory);
        try
        {
            Ai.Unavailable = true;
            var response = await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" });
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Ai.Unavailable = false;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    public async Task The_campaign_name_must_have_2_to_120_characters(string name)
    {
        var store = await StoreKit.CreateAsync(factory);
        (await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = new string('x', 121) })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Anonymous_and_non_admin_staff_are_denied()
    {
        var store = await StoreKit.CreateAsync(factory);
        (await store.Shopper.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var cashier = await store.StaffAsync("caixa");
        (await cashier.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Each_store_is_limited_to_10_requests_per_minute_without_affecting_others()
    {
        var store = await StoreKit.CreateAsync(factory);
        var other = await StoreKit.CreateAsync(factory);
        for (var i = 0; i < 10; i++)
        {
            (await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await store.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await other.Admin.PostAsJsonAsync("/api/v1/campaigns/copy", new { name = "Natal" })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public string? Sent { get; private set; }

        public string? ApiKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Sent = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKey = request.Headers.GetValues("x-api-key").Single();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static AnthropicCampaignCopyGenerator Real(StubHandler handler, string key) =>
        new(new HttpClient(handler), Options.Create(new AiOptions { AnthropicApiKey = key }), NullLogger<AnthropicCampaignCopyGenerator>.Instance);

    [Fact]
    public async Task The_real_adapter_without_a_key_does_not_call_out_and_answers_unavailable()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");
        var result = await Real(handler, "  ").GenerateAsync(new CampaignCopyInput("Flores", "Natal"), default);
        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(Floruna.SharedKernel.ErrorType.Unavailable);
        result.Error.Message.ShouldBe("Geração de textos por IA não está disponível.");
        handler.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task The_real_adapter_parses_and_trims_the_model_output_to_the_nest_limits()
    {
        var text = System.Text.Json.JsonSerializer.Serialize(new
        {
            heroTitle = new string('a', 300),
            heroSubtitle = "  sub  ",
            ctaLabel = "Ver",
            announcementText = "Faixa",
            collectionTitle = "Coleção",
        });
        var handler = new StubHandler(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { stop_reason = "end_turn", content = new[] { new { type = "text", text } } }));
        var result = await Real(handler, "k-123").GenerateAsync(new CampaignCopyInput("Flores", "Natal"), default);
        result.IsSuccess.ShouldBeTrue();
        result.Value.HeroTitle.Length.ShouldBe(120);
        result.Value.HeroSubtitle.ShouldBe("sub");
        handler.ApiKey.ShouldBe("k-123");
        handler.Sent.ShouldNotBeNull().ShouldContain("Campanha: Natal");
        handler.Sent.ShouldContain("Floricultura: Flores");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "oops")]
    [InlineData(HttpStatusCode.OK, "{\"stop_reason\":\"refusal\"}")]
    [InlineData(HttpStatusCode.OK, "{\"content\":[{\"type\":\"text\",\"text\":\"não é json\"}]}")]
    public async Task The_real_adapter_turns_provider_failures_into_503(HttpStatusCode status, string body)
    {
        var result = await Real(new StubHandler(status, body), "k").GenerateAsync(new CampaignCopyInput("Flores", "Natal"), default);
        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(Floruna.SharedKernel.ErrorType.Unavailable);
        result.Error.Message.ShouldBe("Não foi possível gerar os textos agora.");
    }
}
