using Floruna.Application.Shipping;
using Floruna.SharedKernel;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>Melhor Envio falso: guarda o que recebeu e responde o que o teste mandar. Chame <see cref="Reset"/> no começo de cada teste.</summary>
public sealed class FakeMelhorEnvioClient : IMelhorEnvioClient
{
    private int _tokenSeed;

    public List<MelhorEnvioCalculation> Calculations { get; } = [];

    public List<string> CalculateTokens { get; } = [];

    public List<string> Exchanges { get; } = [];

    public List<string> Refreshes { get; } = [];

    public Func<string, MelhorEnvioCalculation, Result<IReadOnlyList<MelhorEnvioRate>>> OnCalculate { get; set; } = null!;

    public Func<string, Result<MelhorEnvioTokens>> OnExchange { get; set; } = null!;

    public Func<string, Result<MelhorEnvioTokens>> OnRefresh { get; set; } = null!;

    public static IReadOnlyList<MelhorEnvioRate> DefaultRates { get; } =
    [
        new("1", "PAC", "Correios", 2_450, 8, null),
        new("2", "SEDEX", "Correios", 3_890, 3, null),
        new("3", ".Package", "Jadlog", 2_100, 6, null),
        new("4", ".Com", "Jadlog", 0, 0, "Serviço indisponível para este trecho"),
    ];

    public FakeMelhorEnvioClient() => Reset();

    public MelhorEnvioTokens NewTokens(TimeSpan? accessLifetime = null)
    {
        var n = Interlocked.Increment(ref _tokenSeed);
        var now = DateTimeOffset.UtcNow;
        return new MelhorEnvioTokens($"access-{n}", $"refresh-{n}", now + (accessLifetime ?? TimeSpan.FromDays(30)), now.AddDays(45));
    }

    public void Reset()
    {
        Calculations.Clear();
        CalculateTokens.Clear();
        Exchanges.Clear();
        Refreshes.Clear();
        OnCalculate = (_, _) => Result.Success(DefaultRates);
        OnExchange = _ => NewTokens();
        OnRefresh = _ => NewTokens();
    }

    public string AuthorizeUrl(string state) => $"https://sandbox.melhorenvio.test/oauth/authorize?client_id=test-client&state={Uri.EscapeDataString(state)}";

    public Task<Result<MelhorEnvioTokens>> ExchangeCodeAsync(string code, CancellationToken cancellationToken)
    {
        Exchanges.Add(code);
        return Task.FromResult(OnExchange(code));
    }

    public Task<Result<MelhorEnvioTokens>> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        Refreshes.Add(refreshToken);
        return Task.FromResult(OnRefresh(refreshToken));
    }

    public Task<Result<IReadOnlyList<MelhorEnvioRate>>> CalculateAsync(string accessToken, MelhorEnvioCalculation calculation, CancellationToken cancellationToken)
    {
        CalculateTokens.Add(accessToken);
        Calculations.Add(calculation);
        return Task.FromResult(OnCalculate(accessToken, calculation));
    }
}
