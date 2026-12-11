using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Floruna.Application.Storefront;
using Floruna.Infrastructure.Platform;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Storefront;

/// <summary>Gera os textos da campanha com o Claude via HTTP (mesmo prompt e schema do <c>AiCopyService</c> do Nest). Sem credencial: 503.</summary>
internal sealed class AnthropicCampaignCopyGenerator(HttpClient http, IOptions<AiOptions> options, ILogger<AnthropicCampaignCopyGenerator> logger) : ICampaignCopyGenerator
{
    private static readonly Error Disabled = Error.Unavailable("INTERNAL_ERROR", "Geração de textos por IA não está disponível.");
    private static readonly Error Failed = Error.Unavailable("INTERNAL_ERROR", "Não foi possível gerar os textos agora.");

    public async Task<Result<CampaignCopy>> GenerateAsync(CampaignCopyInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var apiKey = options.Value.AnthropicApiKey.Trim();
        if (apiKey.Length == 0)
        {
            return Disabled;
        }

        var prompt = "Crie os textos de uma CAMPANHA sazonal desta floricultura.\n\n" +
            $"Floricultura: {input.StoreName}\nCampanha: {input.CampaignName}\n\n" +
            "Escreva no clima da data comemorativa da campanha. Regras de tamanho: heroTitle até ~45 caracteres; heroSubtitle até ~120; " +
            "ctaLabel até ~30 (texto do botão, ex.: \"Ver presentes\"); announcementText até ~90 (faixa no topo do site, pode ter 1 emoji); " +
            "collectionTitle até ~40 (título da coleção de produtos, ex.: \"Presentes para o Dia das Mães\").";

        string[] fields = ["heroTitle", "heroSubtitle", "ctaLabel", "announcementText", "collectionTitle"];
        var properties = new JsonObject();
        foreach (var f in fields)
        {
            properties[f] = new JsonObject { ["type"] = "string" };
        }

        var body = new JsonObject
        {
            ["model"] = options.Value.Model,
            ["max_tokens"] = 500,
            ["output_config"] = new JsonObject
            {
                ["effort"] = "low",
                ["format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["schema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = properties,
                        ["required"] = new JsonArray([.. fields.Select(f => (JsonNode)JsonValue.Create(f))]),
                    },
                },
            },
            ["system"] = "Você é redator publicitário de floriculturas brasileiras. Escreve em português do Brasil, com tom caloroso, elegante e direto. " +
                "Nunca usa aspas nem clichês de IA. Responde SEMPRE no formato JSON pedido.",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
        };

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BaseUrl, "v1/messages")) { Content = JsonContent.Create(body) };
            message.Headers.Add("x-api-key", apiKey);
            message.Headers.Add("anthropic-version", "2023-06-01");
            using var response = await http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("Claude respondeu {Status} ao gerar os textos da campanha.", (int)response.StatusCode);
                return Failed;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
            if (json?["stop_reason"]?.GetValue<string>() == "refusal")
            {
                return Failed;
            }

            var text = json?["content"]?.AsArray().FirstOrDefault(b => b?["type"]?.GetValue<string>() == "text")?["text"]?.GetValue<string>() ?? string.Empty;
            var parsed = JsonNode.Parse(text);
            string Field(string name, int max)
            {
                var value = (parsed?[name]?.GetValue<string>() ?? string.Empty).Trim();
                return value.Length > max ? value[..max] : value;
            }

            return new CampaignCopy(Field("heroTitle", 120), Field("heroSubtitle", 200), Field("ctaLabel", 60), Field("announcementText", 160), Field("collectionTitle", 120));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogError(ex, "Falha ao chamar o Claude para gerar os textos da campanha.");
            return Failed;
        }
    }
}
