using Floruna.Domain.Communications;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Communications;

public sealed class NotificationTemplateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Default_is_version_one_active_and_uses_only_allowed_variables()
    {
        foreach (var key in NotificationTemplateKeys.All)
        {
            var template = NotificationTemplate.CreateDefault(TenantId.New(), key, Now);
            template.Version.ShouldBe(1);
            template.Active.ShouldBeTrue();
            template.Source.ShouldBe(TemplateSources.Default);
            NotificationTemplate.Validate(key, template.Subject, template.Body).IsSuccess.ShouldBeTrue();
        }
    }

    [Fact]
    public void Publishing_creates_the_next_version_and_refuses_unknown_variables()
    {
        var v1 = NotificationTemplate.CreateDefault(TenantId.New(), NotificationTemplateKeys.AbandonedCart, Now);
        var author = Guid.NewGuid();

        var v2 = v1.PublishNext("Voltou? — {{storeName}}", "Oi, {{ customerName }}!", author, Now.AddMinutes(1));
        v2.IsSuccess.ShouldBeTrue();
        v2.Value.Version.ShouldBe(2);
        v2.Value.Source.ShouldBe(TemplateSources.Store);
        v2.Value.PublishedBy.ShouldBe(author);
        v2.Value.TenantId.ShouldBe(v1.TenantId);

        var bad = v1.PublishNext("Pedido {{orderId}}", "Oi", null, Now);
        bad.IsFailure.ShouldBeTrue();
        bad.Error.Type.ShouldBe(ErrorType.Validation);
        bad.Error.Message.ShouldContain("orderId");

        v1.Deactivate(Now);
        v1.Active.ShouldBeFalse();
    }

    [Fact]
    public void Render_blanks_missing_variables_and_caps_the_subject()
    {
        var rendered = NotificationTemplate.Render("Olá {{customerName}}{{missing}}", "  {{storeName}} / {{ total }}  ", new Dictionary<string, string> { ["customerName"] = "Ana", ["storeName"] = "Flora", ["total"] = "R$ 10,00" });
        rendered.Subject.ShouldBe("Olá Ana");
        rendered.Body.ShouldBe("Flora / R$ 10,00");
        NotificationTemplate.Render(new string('a', 300), "x", new Dictionary<string, string>()).Subject.Length.ShouldBe(200);
    }

    [Fact]
    public void Unknown_key_is_refused()
    {
        NotificationTemplate.Validate("nada", "abc", "abc").IsFailure.ShouldBeTrue();
    }
}
