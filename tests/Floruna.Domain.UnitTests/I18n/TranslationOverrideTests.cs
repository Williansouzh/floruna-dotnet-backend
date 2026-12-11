using Floruna.Domain.I18n;

namespace Floruna.Domain.UnitTests.I18n;

public sealed class TranslationOverrideTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("pt-BR", "admin.orders.title", "Pedidos {count, plural, one {# item} other {# itens}}", true)]
    [InlineData("en-US", "admin.x", "", true)]
    [InlineData("fr-FR", "admin.x", "oi", false)]
    [InlineData("pt-BR", "   ", "oi", false)]
    public void Validates_locale_and_key(string locale, string key, string value, bool ok) =>
        TranslationOverride.Validate(locale, key, value).IsSuccess.ShouldBe(ok);

    [Fact]
    public void Value_over_the_limit_is_refused()
    {
        TranslationOverride.Validate("pt-BR", "k", new string('a', 2_000)).IsSuccess.ShouldBeTrue();
        TranslationOverride.Validate("pt-BR", "k", new string('a', 2_001)).Error.Code.ShouldBe("I18N_VALUE_TOO_LONG");
    }

    [Fact]
    public void Html_with_attributes_is_refused_but_bare_tags_pass_for_the_front()
    {
        TranslationOverride.Validate("pt-BR", "admin.x", "<a href=\"x\">oi</a>").Error.Code.ShouldBe("I18N_HTML_NOT_ALLOWED");
        TranslationOverride.Validate("pt-BR", "admin.x", "<strong>oi</strong>").IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Api_keys_only_accept_the_bold_tag()
    {
        TranslationOverride.Validate("pt-BR", "api.otp.expiry", "vale <b>10 min</b>").IsSuccess.ShouldBeTrue();
        var refused = TranslationOverride.Validate("pt-BR", "api.otp.expiry", "vale <i>10 min</i>");
        refused.Error.Code.ShouldBe("I18N_TAG_NOT_SUPPORTED");
    }

    [Theory]
    [InlineData("Olá {name")]
    [InlineData("Olá name}")]
    public void Unbalanced_braces_are_refused(string value) =>
        TranslationOverride.Validate("pt-BR", "k", value).Error.Code.ShouldBe("I18N_INVALID_ICU");

    [Fact]
    public void Create_and_update_keep_the_identity_and_move_the_audit_fields()
    {
        var author = Guid.NewGuid();
        var created = TranslationOverride.Create("en-US", "admin.x", "Hello", "hash1", author, Now).Value;
        created.Update("Hi", "hash2", Guid.NewGuid(), Now.AddHours(1));
        created.Value.ShouldBe("Hi");
        created.BaselineHash.ShouldBe("hash2");
        created.UpdatedAt.ShouldBe(Now.AddHours(1));
        created.CreatedAt.ShouldBe(Now);
    }
}
