using Floruna.Application.Integrations;

namespace Floruna.Application.UnitTests.Integrations;

public sealed class WebhookSigningTests
{
    [Fact]
    public void The_signature_is_sha256_hmac_in_lowercase_hex()
    {
        // Vetor conhecido do HMAC-SHA256 (chave "key", texto "The quick brown fox jumps over the lazy dog").
        WebhookSigning.Sign("key", "The quick brown fox jumps over the lazy dog")
            .ShouldBe("sha256=f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8");
    }

    [Fact]
    public void The_response_snippet_collapses_whitespace_and_is_cut_at_200()
    {
        WebhookSigning.Snippet("  a \n\n b\t c ").ShouldBe("a b c");
        WebhookSigning.Snippet(new string('z', 500)).Length.ShouldBe(200);
        WebhookSigning.Snippet(null).ShouldBeEmpty();
    }

    [Fact]
    public void Errors_never_carry_tokens_or_webhook_secrets()
    {
        WebhookSigning.Safe("falhou com Bearer abc.def e whsec_AbC-123_x ok").ShouldBe("falhou com Bearer [redacted] e [secret] ok");
        WebhookSigning.Safe(new string('e', 500)).Length.ShouldBe(300);
    }
}
