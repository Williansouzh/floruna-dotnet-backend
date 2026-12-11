using Floruna.Application.Abstractions;
using Floruna.Application.Tenants;
using Floruna.Domain.Platform;
using Floruna.SharedKernel;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Floruna.Application.UnitTests.Tenants;

public sealed class TlsAllowedHandlerTests
{
    private readonly ITenantResolver _resolver = Substitute.For<ITenantResolver>();

    private TlsAllowedHandler Handler() => new(_resolver, Options.Create(new PlatformSettings { Domain = "floruna.com.br" }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("loja.localhost")]
    [InlineData("203.0.113.10")]
    [InlineData("[::1]")]
    [InlineData("floruna.com.br:443")] // como no Nest: ":" conta como IPv6; o Caddy manda o host sem porta
    public async Task Local_hosts_and_ip_addresses_never_get_a_certificate(string? domain)
    {
        var result = await Handler().Handle(new TlsAllowedQuery(domain), CancellationToken.None);

        result.Error.ShouldBe(TlsAllowedHandler.NotServed);
        await _resolver.DidNotReceiveWithAnyArgs().ResolveByHostAsync(default!, default);
    }

    [Theory]
    [InlineData("floruna.com.br")]
    [InlineData("WWW.Floruna.com.br")]
    public async Task The_platform_root_is_always_served(string domain)
    {
        var result = await Handler().Handle(new TlsAllowedQuery(domain), CancellationToken.None);

        result.Value.Allowed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_host_is_served_only_when_it_resolves_to_a_store()
    {
        _resolver.ResolveByHostAsync("www.minhaflora.com.br", Arg.Any<CancellationToken>())
            .Returns(new ResolvedTenant(new TenantId(Guid.CreateVersion7()), "minha-flora", TenantStatus.Active, TenantPlan.Pro));

        (await Handler().Handle(new TlsAllowedQuery("www.minhaflora.com.br"), CancellationToken.None)).Value.Allowed.ShouldBeTrue();
        (await Handler().Handle(new TlsAllowedQuery("qualquer.com"), CancellationToken.None)).Error.ShouldBe(TlsAllowedHandler.NotServed);
    }
}
