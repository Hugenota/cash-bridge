using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

public sealed class ToneBadgeTests : UiTestContext
{
    // The icon says the same as the color, so the meaning does not depend on seeing colors.
    [Theory]
    [InlineData(ResultTone.Info, "schedule")]
    [InlineData(ResultTone.Success, "check_circle")]
    [InlineData(ResultTone.Attention, "help")]
    [InlineData(ResultTone.Refused, "block")]
    [InlineData(ResultTone.Closed, "do_not_disturb_on")]
    public void Badge_displayed_hasTextAndSilentIconOfItsTone(ResultTone tone, string icon)
    {
        var badge = Render<ToneBadge>(parameters => parameters.Add(badge => badge.Tone, tone).Add(badge => badge.Text, "No cash"));

        badge.Find(".status-text").TextContent.ShouldBe("No cash");
        badge.Find(".rzi").TextContent.Trim().ShouldBe(icon);
        badge.Find(".rzi").GetAttribute("aria-hidden").ShouldBe("true");
    }
}
