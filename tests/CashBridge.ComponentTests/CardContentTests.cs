using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

/// <summary>The number tile, the message in a card and the empty state.</summary>
public sealed class CardContentTests : UiTestContext
{
    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void Tile_displayed_isFilterButtonWithNameAndNumber(bool selected, string expected)
    {
        var tile = Tile(4, selected).Find("button");

        tile.GetAttribute("aria-pressed").ShouldBe(expected);
        tile.QuerySelector(".tile-name")!.TextContent.ShouldBe("Need attention");
        tile.QuerySelector(".tile-value")!.TextContent.ShouldBe("4");
        tile.QuerySelector(".tone-attention")!.GetAttribute("aria-hidden").ShouldBe("true");
    }

    // The filter still works when the number is not known, and zero would be a lie.
    [Fact]
    public void Tile_withoutNumber_showsDash() =>
        Tile(null, selected: false).Find(".tile-value").TextContent.ShouldBe("\u2013");

    [Theory]
    [InlineData("en", "12,345")]
    [InlineData("pl", "12\u00a0345")]
    public void Tile_withLargeNumber_groupsDigitsOfTheLanguage(string language, string expected)
    {
        UseLanguage(language);

        Tile(12_345, selected: false).Find(".tile-value").TextContent.ShouldBe(expected);
    }

    [Fact]
    public async Task Tile_clicked_reportsIt()
    {
        var clicks = 0;
        var tile = Render<NumberTile>(parameters => parameters
            .Add(shown => shown.Name, "All").Add(shown => shown.Icon, "receipt_long")
            .Add(shown => shown.OnClick, () => clicks++));

        await tile.Find("button").ClickAsync();

        clicks.ShouldBe(1);
    }

    [Theory]
    [InlineData(ResultTone.Info, "tone-info")]
    [InlineData(ResultTone.Attention, "tone-attention")]
    public void Notice_displayed_hasColorOfItsTone(ResultTone tone, string expectedClass)
    {
        var notice = Render<Notice>(parameters => parameters
            .Add(shown => shown.Icon, "help").Add(shown => shown.Tone, tone)
            .AddChildContent("The amount stays on hold.")).Find("[role=note]");

        notice.ClassList.ShouldContain(expectedClass);
        notice.QuerySelector("p")!.TextContent.ShouldBe("The amount stays on hold.");
    }

    [Fact]
    public void EmptyState_displayed_saysWhatHappenedAndWhatToDo()
    {
        var state = Render<EmptyState>(parameters => parameters
            .Add(shown => shown.Icon, "search_off")
            .Add(shown => shown.Heading, "No such transaction")
            .Add(shown => shown.Text, "Check the number.")
            .AddChildContent("<button>Clear filters</button>"));

        state.Find("h2").TextContent.ShouldBe("No such transaction");
        state.Find("p").TextContent.ShouldBe("Check the number.");
        state.Find("button").TextContent.ShouldBe("Clear filters");
        state.Find(".tone-closed").GetAttribute("aria-hidden").ShouldBe("true");
    }

    private IRenderedComponent<NumberTile> Tile(int? value, bool selected) =>
        Render<NumberTile>(parameters => parameters
            .Add(tile => tile.Name, "Need attention")
            .Add(tile => tile.Value, value)
            .Add(tile => tile.Icon, "help")
            .Add(tile => tile.Tone, ResultTone.Attention)
            .Add(tile => tile.Selected, selected));
}
