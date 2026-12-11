using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Floruna.Application.Tenants;
using Floruna.SharedKernel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Floruna.Infrastructure.Platform;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    /// <summary>Credencial da plataforma. Vazia = recurso desligado (o painel esconde o botão "gerar com IA").</summary>
    public string AnthropicApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = "claude-opus-4-8";

    public Uri BaseUrl { get; set; } = new("https://api.anthropic.com/");
}

/// <summary>Gera os textos do banner da vitrine com o Claude via HTTP (mesma decisão do Nest: sem SDK).</summary>
internal sealed class AnthropicStoreCopyGenerator(HttpClient http, IOptions<AiOptions> options, ILogger<AnthropicStoreCopyGenerator> logger) : IStoreCopyGenerator
{
    private static readonly Error Disabled = Error.Unavailable("INTERNAL_ERROR", "Geração de textos por IA não está disponível.");
    private static readonly Error Failed = Error.Unavailable("INTERNAL_ERROR", "Não foi possível gerar os textos agora.");

    private static readonly Dictionary<string, string> Personality = new()
    {
        ["romantica"] = "romântica e afetuosa",
        ["sofisticada"] = "sofisticada e atemporal",
        ["natural"] = "natural e orgânica",
        ["moderna"] = "moderna e clean",
        ["vibrante"] = "jovem e festiva",
    };

    private static readonly Dictionary<string, string> Occasion = new()
    {
        ["diaADia"] = "buquês do dia a dia",
        ["casamentos"] = "casamentos e eventos",
        ["presentes"] = "presentes e datas comemorativas",
        ["corporativo"] = "clientes corporativos e assinaturas",
    };

    private static readonly Dictionary<string, string> Goal = new()
    {
        ["venderEntregar"] = "vender e entregar online",
        ["vitrineWhatsapp"] = "ser vitrine e fechar pelo WhatsApp",
        ["agendaEventos"] = "divulgar a agenda de eventos",
    };

    public bool Enabled => !string.IsNullOrWhiteSpace(options.Value.AnthropicApiKey);

    public async Task<Result<StoreCopy>> GenerateAsync(StoreCopyInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Enabled)
        {
            return Disabled;
        }

        var details = new List<string> { $"Nome da floricultura: {input.StoreName}" };
        if (input.Personality is not null && Personality.TryGetValue(input.Personality, out var personality))
        {
            details.Add($"Personalidade da marca: {personality}");
        }

        var occasions = string.Join(", ", input.Occasions.Where(Occasion.ContainsKey).Select(o => Occasion[o]));
        if (occasions.Length > 0)
        {
            details.Add($"O que mais vende: {occasions}");
        }

        if (input.Goal is not null && Goal.TryGetValue(input.Goal, out var goal))
        {
            details.Add($"Objetivo: {goal}");
        }

        if (input.Region.Length > 0)
        {
            details.Add($"Região de atendimento: {input.Region}");
        }

        var prompt = "Crie os textos do banner principal da vitrine desta floricultura.\n\n" + string.Join('\n', details) +
            "\n\nRegras de tamanho: heroTitle até ~45 caracteres; heroSubtitle até ~120 caracteres; tagline até ~30 caracteres. " +
            "O título deve ser convidativo e específico da marca (não genérico).";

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
                        ["properties"] = new JsonObject
                        {
                            ["heroTitle"] = new JsonObject { ["type"] = "string" },
                            ["heroSubtitle"] = new JsonObject { ["type"] = "string" },
                            ["tagline"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("heroTitle", "heroSubtitle", "tagline"),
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
            message.Headers.Add("x-api-key", options.Value.AnthropicApiKey.Trim());
            message.Headers.Add("anthropic-version", "2023-06-01");
            using var response = await http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("Claude respondeu {Status} ao gerar os textos da vitrine.", (int)response.StatusCode);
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

            return new StoreCopy(Field("heroTitle", 80), Field("heroSubtitle", 160), Field("tagline", 80));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogError(ex, "Falha ao chamar o Claude para gerar os textos da vitrine.");
            return Failed;
        }
    }
}
