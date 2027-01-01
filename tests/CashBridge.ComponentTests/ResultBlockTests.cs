using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

public sealed class ResultBlockTests : UiTestContext
{
    [Theory]
    [InlineData(ResultTone.Info, "tone-info")]
    [InlineData(ResultTone.Success, "tone-success")]
    [InlineData(ResultTone.Attention, "tone-attention")]
    [InlineData(ResultTone.Refused, "tone-refused")]
    [InlineData(ResultTone.Closed, "tone-closed")]
    public void Result_displayed_hasHeadingDescriptionAndSilentIconInItsTone(ResultTone tone, string expectedClass)
    {
        var result = Render<ResultBlock>(parameters => parameters
            .Add(block => block.Icon, "check_circle")
            .Add(block => block.Tone, tone)
            .Add(block => block.Heading, "Cash paid out")
            .AddChildContent("<p>The amount was taken from your account.</p>"));

        result.Find("h1").TextContent.ShouldBe("Cash paid out");
        result.Find("p").TextContent.ShouldBe("The amount was taken from your account.");
        var icon = result.Find($".{expectedClass}");
        icon.GetAttribute("aria-hidden").ShouldBe("true");
        icon.TextContent.Trim().ShouldBe("check_circle");
    }
}
