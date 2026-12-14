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

    public List<MelhorEnvioShipment> Carts { get; } = [];

    public List<string> Checkouts { get; } = [];

    public List<string> Generates { get; } = [];

    public List<string> Prints { get; } = [];

    public List<string> Tracks { get; } = [];

    public List<string> Cancels { get; } = [];

    public Func<string, MelhorEnvioShipment, Result<MelhorEnvioCartItem>> OnAddToCart { get; set; } = null!;

    public Func<string, Result> OnCheckout { get; set; } = null!;

    public Func<string, Result> OnGenerate { get; set; } = null!;

    public Func<string, Result<string>> OnPrint { get; set; } = null!;

    public Func<string, Result<MelhorEnvioTracking>> OnTrack { get; set; } = null!;

    public Func<string, Result> OnCancel { get; set; } = null!;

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
        Carts.Clear();
        Checkouts.Clear();
        Generates.Clear();
        Prints.Clear();
        Tracks.Clear();
        Cancels.Clear();
        var cartSeed = 0;
        OnAddToCart = (_, _) => new MelhorEnvioCartItem($"cart-{Interlocked.Increment(ref cartSeed):0000}-0000-0000-0000-000000000000", $"ORD-{cartSeed:000000}", 1_890);
        OnCheckout = _ => Result.Success();
        OnGenerate = _ => Result.Success();
        OnPrint = id => $"https://sandbox.melhorenvio.test/imprimir/{id}";
        OnTrack = _ => new MelhorEnvioTracking("released", "ME123456789BR");
        OnCancel = _ => Result.Success();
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

    public Task<Result<MelhorEnvioCartItem>> AddToCartAsync(string accessToken, MelhorEnvioShipment shipment, CancellationToken cancellationToken)
    {
        Carts.Add(shipment);
        return Task.FromResult(OnAddToCart(accessToken, shipment));
    }

    public Task<Result> CheckoutAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        Checkouts.Add(cartItemId);
        return Task.FromResult(OnCheckout(cartItemId));
    }

    public Task<Result> GenerateAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        Generates.Add(cartItemId);
        return Task.FromResult(OnGenerate(cartItemId));
    }

    public Task<Result<string>> PrintAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        Prints.Add(cartItemId);
        return Task.FromResult(OnPrint(cartItemId));
    }

    public Task<Result<MelhorEnvioTracking>> TrackAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        Tracks.Add(cartItemId);
        return Task.FromResult(OnTrack(cartItemId));
    }

    public Task<Result> CancelAsync(string accessToken, string cartItemId, CancellationToken cancellationToken)
    {
        Cancels.Add(cartItemId);
        return Task.FromResult(OnCancel(cartItemId));
    }
}
