using Floruna.Api.Security;
using Floruna.Application.Fiscal;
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
            [$"{RateLimitingSettings.SectionName}:{nameof(RateLimitingSettings.AuthPermitLimit)}"] = "10000",
            [$"{RateLimitingSettings.SectionName}:{nameof(RateLimitingSettings.CheckoutPermitLimit)}"] = "10000",
        }));

        builder.ConfigureServices(services =>
            services.AddControllers().AddApplicationPart(typeof(ContractProbeController).Assembly));

        // Nenhuma chamada externa de verdade nos testes: o provedor fiscal é um falso, observável pelo teste.
        builder.ConfigureTestServices(services => services
            .AddSingleton<FakeFiscalProvider>().AddSingleton<IFiscalProvider>(sp => sp.GetRequiredService<FakeFiscalProvider>())
            .AddSingleton<FakeWebhookSender>().AddSingleton<global::Floruna.Application.Integrations.IWebhookSender>(sp => sp.GetRequiredService<FakeWebhookSender>()));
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
    public List<(string ProviderId, string Reason)> Cancellations { get; } = [];

    public bool Fail { get; set; }

    public Task<Result> CancelAsync(string providerId, string reason, CancellationToken cancellationToken)
    {
        Cancellations.Add((providerId, reason));
        return Task.FromResult(Fail ? Result.Failure(Error.Upstream("FISCAL_PROVIDER_ERROR", "Provedor recusou.")) : Result.Success());
    }
}

/// <summary>Parceiro falso dos webhooks: guarda cada POST (por URL) e responde o status configurado.</summary>
public sealed class FakeWebhookSender : global::Floruna.Application.Integrations.IWebhookSender
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _status = new();

    public System.Collections.Concurrent.ConcurrentQueue<(string Url, string Body, IReadOnlyDictionary<string, string> Headers)> Received { get; } = new();

    public void RespondWith(string url, int status) => _status[url] = status;

    public Task<global::Floruna.Application.Integrations.WebhookSendResult> SendAsync(
        string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        Received.Enqueue((url, body, headers));
        var status = _status.GetValueOrDefault(url, 200);
        return Task.FromResult(new global::Floruna.Application.Integrations.WebhookSendResult(status, status == 200 ? "ok" : "erro do parceiro"));
    }
}
