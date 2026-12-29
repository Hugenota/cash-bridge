using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

public sealed class TransactionTimelineTests : UiTestContext
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Events_displayed_keepOrderAndMarkOnlyLastAsCurrent()
    {
        var timeline = Timeline(
            new(TransactionStatus.AwaitingAuthorization, Start),
            new(TransactionStatus.Authorized, Start.AddSeconds(5)),
            new(TransactionStatus.Dispensing, Start.AddSeconds(7)));

        timeline.FindAll(".rz-badge").Select(badge => badge.TextContent.Trim())
            .ShouldBe(["Awaiting authorization", "Authorized", "Dispensing cash"]);
        timeline.FindAll("[aria-current=step]").ShouldHaveSingleItem().TextContent.ShouldContain("Dispensing cash");
    }

    [Theory]
    [InlineData("en", "2 Jan 2026, 11:00:00 UTC")]
    [InlineData("pl", "2 sty 2026, 11:00:00 UTC")]
    public void EventTime_displayed_isUtcInChosenLanguage(string language, string expected)
    {
        UseLanguage(language);

        var time = Timeline(new TransactionTimelineEntry(
            TransactionStatus.Authorized, new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.FromHours(1)))).Find("time");

        time.TextContent.ShouldBe(expected);
        time.GetAttribute("datetime").ShouldBe("2026-01-02T11:00:00Z");
    }

    [Fact]
    public void NoEvents_displayed_saysSo() =>
        Timeline().Markup.ShouldContain("No events yet");

    private IRenderedComponent<TransactionTimeline> Timeline(params TransactionTimelineEntry[] entries) =>
        Render<TransactionTimeline>(parameters => parameters.Add(timeline => timeline.Entries, entries));
}
