using Floruna.Domain.Integrations;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Integrations;

public sealed class IntegrationConfigTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("https://hooks.parceiro.com.br/floruna", true)]
    [InlineData("https://parceiro.com.br:8443/a?b=c", true)]
    [InlineData("http://parceiro.com.br/a", false)]
    [InlineData("https://user:senha@parceiro.com.br/a", false)]
    [InlineData("https://localhost/a", false)]
    [InlineData("https://127.0.0.1/a", false)]
    [InlineData("https://10.1.2.3/a", false)]
    [InlineData("https://172.20.0.1/a", false)]
    [InlineData("https://172.32.0.1/a", true)]
    [InlineData("https://192.168.0.10/a", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://metadata.google.internal/a", false)]
    [InlineData("https://servidor.local/a", false)]
    [InlineData("https://[::1]/a", false)]
    [InlineData("https://[fd00::1]/a", false)]
    [InlineData("https://[fe80::1]/a", false)]
    [InlineData("nao-e-url", false)]
    public void Webhook_url_policy_blocks_plain_http_credentials_and_private_addresses(string url, bool allowed) =>
        WebhookUrlPolicy.Validate(url).IsSuccess.ShouldBe(allowed);

    [Fact]
    public void Defaults_and_activation_rules()
    {
        var config = IntegrationConfig.CreateEmpty(TenantId.New(), Now);
        config.WebhookEvents.ShouldBe(["order.created", "order.placed", "order.status_changed"]);
        config.HasSecret.ShouldBeFalse();

        var blocked = config.Apply(new IntegrationPatch(null, true, null), Now);
        blocked.IsFailure.ShouldBeTrue();
        blocked.Error.Message.ShouldBe("Informe a URL antes de ativar o webhook.");

        config.Apply(new IntegrationPatch(" https://hooks.parceiro.com.br/x ", true, ["order.placed", "order.placed", "payment.paid"]), Now).IsSuccess.ShouldBeTrue();
        config.WebhookUrl.ShouldBe("https://hooks.parceiro.com.br/x");
        config.WebhookEvents.ShouldBe(["order.placed", "payment.paid"]);
        config.WebhookActive.ShouldBeTrue();

        config.Apply(new IntegrationPatch("http://inseguro.com/x", null, null), Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void The_subscription_mirrors_the_config_and_reactivation_clears_the_disabled_state()
    {
        var subscription = WebhookSubscription.Create(TenantId.New(), "https://hooks.parceiro.com.br/x", Now);
        subscription.State.ShouldBe(SubscriptionStates.Healthy);

        subscription.Mirror(["order.placed"], true, "v1:segredo", Now);
        subscription.Active.ShouldBeTrue();
        subscription.SecretEncrypted.ShouldBe("v1:segredo");

        subscription.Mirror(["order.placed"], false, null, Now);
        subscription.State.ShouldBe(SubscriptionStates.Disabled);
        subscription.SecretEncrypted.ShouldBe("v1:segredo");

        subscription.Mirror(["order.placed", "payment.paid"], true, null, Now);
        subscription.State.ShouldBe(SubscriptionStates.Healthy);
        subscription.Events.Count.ShouldBe(2);
    }

    [Fact]
    public void Event_catalog_has_no_duplicates()
    {
        IntegrationEventTypes.All.Distinct().Count().ShouldBe(IntegrationEventTypes.All.Count);
        IntegrationEventTypes.Defaults.ShouldAllBe(e => IntegrationEventTypes.All.Contains(e));
    }
}
