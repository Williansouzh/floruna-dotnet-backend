using Floruna.Api.Security;
using Floruna.Application.Fiscal;
using Floruna.Application.Integrations;
using Floruna.Application.Shipping;
using Floruna.Application.Storefront;
using Floruna.SharedKernel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>
/// Sobe a API de verdade em memória (TestServer) contra um PostgreSQL REAL
/// num container descartável. Nada de banco em memória fingindo ser
/// Postgres: índices únicos, FKs e transações se comportam como em produção.
/// </summary>
public sealed class FlorunaApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string AllowedOrigin = "http://loja.test:3000";
    public const string JwtSecret = "integration-tests-secret-0123456789abcdef";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync() => await _postgres.StartAsync();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cors:AllowedOrigins:0"] = AllowedOrigin,
            ["ConnectionStrings:Floruna"] = ConnectionString,
            ["Database:MigrateOnStartup"] = "true",
            ["Jwt:Secret"] = JwtSecret,
            ["BackgroundJobs:Enabled"] = "false",
            ["Secrets:EncryptionKey"] = "dGVzdHMtb25seS1lbmNyeXB0aW9uLWtleS0zMmJ5dGU=",
            ["Platform:ApiPublicUrl"] = "https://api.floruna.test",
            ["MelhorEnvio:Environment"] = "sandbox",
            ["MelhorEnvio:ClientId"] = "test-client",
            ["MelhorEnvio:ClientSecret"] = "test-secret",
            ["MelhorEnvio:RedirectUri"] = "https://floruna.test/api/v1/shipping/oauth/callback",
            [$"{RateLimitingSettings.SectionName}:{nameof(RateLimitingSettings.AuthPermitLimit)}"] = "10000",
            [$"{RateLimitingSettings.SectionName}:{nameof(RateLimitingSettings.CheckoutPermitLimit)}"] = "10000",
        }));

        builder.ConfigureServices(services =>
            services.AddControllers().AddApplicationPart(typeof(ContractProbeController).Assembly));

        // Nenhuma chamada externa de verdade nos testes: o provedor fiscal é um falso, observável pelo teste.
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<FakeFiscalProvider>().AddSingleton<IFiscalProvider>(sp => sp.GetRequiredService<FakeFiscalProvider>());
            services.AddSingleton<FakeMelhorEnvioClient>().AddSingleton<IMelhorEnvioClient>(sp => sp.GetRequiredService<FakeMelhorEnvioClient>());
            services.AddSingleton<FakeWebhookTransport>().AddSingleton<IWebhookTransport>(sp => sp.GetRequiredService<FakeWebhookTransport>());
            services.AddSingleton<FakeCampaignCopyGenerator>().AddSingleton<ICampaignCopyGenerator>(sp => sp.GetRequiredService<FakeCampaignCopyGenerator>());
        });
    }
}

/// <summary>
/// Todas as classes de integração compartilham UM container e rodam em
/// sequência (mesma collection): evita migrations concorrentes no mesmo banco.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<FlorunaApiFactory>
{
    public const string Name = "api";
}

/// <summary>Provedor fiscal falso: guarda o que recebeu e pode ser instruído a falhar.</summary>
public sealed class FakeFiscalProvider : IFiscalProvider
{
    public bool EmitsOnlineOrders { get; set; } = true;

    public List<(string ProviderId, string Reason)> Cancellations { get; } = [];

    public bool Fail { get; set; }

    public List<FiscalEmitRequest> Emissions { get; } = [];

    /// <summary>O que o provedor responde à emissão (padrão: autorizada).</summary>
    public Func<FiscalEmitRequest, Result<FiscalEmitResult>> OnEmit { get; set; } = _ =>
        new FiscalEmitResult("prov-1", "authorized", "chave44", "10", "1", "proto", "https://danfe", "https://xml", string.Empty);

    /// <summary>XML que o provedor devolve (padrão: um que cita a chave da última emissão com aquele id).</summary>
    public Func<string, Result<string>>? OnXml { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _keys = new();

    public Task<Result<FiscalEmitResult>> EmitAsync(FiscalEmitRequest request, CancellationToken cancellationToken)
    {
        Emissions.Add(request);
        var result = OnEmit(request);
        if (result.IsSuccess)
        {
            _keys[result.Value.Id] = result.Value.Chave;
        }

        return Task.FromResult(result);
    }

    /// <summary>XML do evento de cancelamento (padrão: um que cita a chave da nota).</summary>
    public Func<string, Result<string>>? OnCancellationXml { get; set; }

    public Task<Result<string>> GetCancellationXmlAsync(string providerId, CancellationToken cancellationToken) =>
        Task.FromResult(OnCancellationXml?.Invoke(providerId) ?? $"<procEventoNFe>{_keys.GetValueOrDefault(providerId)}</procEventoNFe>");

    public Task<Result<byte[]>> GetDanfeAsync(string providerId, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(System.Text.Encoding.UTF8.GetBytes($"%PDF {providerId}")));

    public Task<Result<string>> GetXmlAsync(string providerId, CancellationToken cancellationToken) =>
        Task.FromResult(OnXml?.Invoke(providerId) ?? $"<nfeProc>{_keys.GetValueOrDefault(providerId)}</nfeProc>");

    public Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        Cancellations.Add((providerId, reason));
        return Task.FromResult(Fail ? Result.Failure(Error.Upstream("FISCAL_PROVIDER_ERROR", "Provedor recusou.")) : Result.Success());
    }
}

/// <summary>IA falsa de textos de campanha: guarda o que recebeu e pode simular a plataforma sem credencial.</summary>
public sealed class FakeCampaignCopyGenerator : ICampaignCopyGenerator
{
    public List<CampaignCopyInput> Calls { get; } = [];

    public bool Unavailable { get; set; }

    public Task<Result<CampaignCopy>> GenerateAsync(CampaignCopyInput input, CancellationToken cancellationToken)
    {
        Calls.Add(input);
        return Task.FromResult<Result<CampaignCopy>>(Unavailable
            ? Error.Unavailable("INTERNAL_ERROR", "Geração de textos por IA não está disponível.")
            : new CampaignCopy("Título", "Subtítulo", "Ver presentes", "Faixa", "Coleção"));
    }
}

/// <summary>Transporte de webhooks falso: guarda cada requisição e responde pelo <see cref="Responder"/> (padrão 200). Nenhuma chamada de rede.</summary>
public sealed class FakeWebhookTransport : IWebhookTransport
{
    private readonly object _lock = new();
    private readonly List<SentWebhook> _requests = [];

    public Func<Uri, WebhookTransportResponse> Responder { get; set; } = _ => new WebhookTransportResponse(200, "ok");

    public IReadOnlyList<SentWebhook> To(string url)
    {
        lock (_lock)
        {
            return [.. _requests.Where(r => r.Url.ToString() == url)];
        }
    }

    public Task<WebhookTransportResponse> PostAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _requests.Add(new SentWebhook(url, body, headers));
        }

        return Task.FromResult(Responder(url));
    }
}

public sealed record SentWebhook(Uri Url, string Body, IReadOnlyDictionary<string, string> Headers);
