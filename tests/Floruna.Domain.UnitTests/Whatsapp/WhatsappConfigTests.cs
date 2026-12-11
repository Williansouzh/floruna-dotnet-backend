using Floruna.Domain.Whatsapp;
using Floruna.SharedKernel;

namespace Floruna.Domain.UnitTests.Whatsapp;

public sealed class WhatsappConfigTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static WhatsappConfig Empty() => WhatsappConfig.CreateEmpty(TenantId.New(), Now);

    [Fact]
    public void A_new_config_is_off_and_has_no_routing_number_or_token()
    {
        var config = Empty();
        config.Active.ShouldBeFalse();
        config.PhoneNumberId.ShouldBeNull();
        config.HasAccessToken.ShouldBeFalse();
        config.Templates.ShouldBeEmpty();
    }

    [Fact]
    public void Absent_fields_do_not_change_and_blank_phone_becomes_null()
    {
        var config = Empty();
        config.Apply(new WhatsappConfigPatch(" waba-1 ", " 555 ", " (11) 99999-0000 ", [new("orderConfirmed", " pedido_ok ")], "v1:cifrado", null), Now).IsSuccess.ShouldBeTrue();
        config.WabaId.ShouldBe("waba-1");
        config.PhoneNumberId.ShouldBe("555");
        config.DisplayNumber.ShouldBe("(11) 99999-0000");
        config.Templates.ShouldHaveSingleItem().Name.ShouldBe("pedido_ok");

        config.Apply(new WhatsappConfigPatch(null, "  ", null, null, null, null), Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        config.PhoneNumberId.ShouldBeNull();
        config.WabaId.ShouldBe("waba-1");
        config.HasAccessToken.ShouldBeTrue();
        config.Templates.Count.ShouldBe(1);

        config.Apply(new WhatsappConfigPatch(null, null, null, [], string.Empty, null), Now.AddMinutes(2)).IsSuccess.ShouldBeTrue();
        config.Templates.ShouldBeEmpty();
        config.HasAccessToken.ShouldBeFalse();
    }

    [Theory]
    [InlineData("", "555", "tok")]
    [InlineData("waba", "", "tok")]
    [InlineData("waba", "555", "")]
    public void Activating_requires_waba_number_and_token(string waba, string phone, string token)
    {
        var result = Empty().Apply(new WhatsappConfigPatch(waba, phone, null, null, token, true), Now);
        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Validation);
    }

    [Fact]
    public void Activating_with_everything_set_works_and_clearing_the_token_while_active_is_refused()
    {
        var config = Empty();
        config.Apply(new WhatsappConfigPatch("waba", "555", null, null, "tok", true), Now).IsSuccess.ShouldBeTrue();
        config.Active.ShouldBeTrue();
        config.Apply(new WhatsappConfigPatch(null, null, null, null, string.Empty, null), Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Conversation_hand_off_records_state_and_trims_the_reason()
    {
        var conversation = ConversationRef.Open(TenantId.New(), "5511999990000", "555", null, Now);
        conversation.State.ShouldBe(ConversationStates.Open);
        conversation.Consent.ShouldBe(ConsentStates.Unknown);
        conversation.HandOffToHuman(new string('x', 300), Now.AddMinutes(1));
        conversation.State.ShouldBe(ConversationStates.HandedOff);
        conversation.HandoffReason.Length.ShouldBe(200);
        conversation.HandedOffAt.ShouldBe(Now.AddMinutes(1));
    }
}
