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

        timeline.FindAll(".status-text").Select(text => text.TextContent)
            .ShouldBe(["Awaiting authorization", "Authorized", "Dispensing cash"]);
        timeline.FindAll("[aria-current=step]").ShouldHaveSingleItem().TextContent.ShouldContain("Dispensing cash");
    }

    [Fact]
    public void Events_displayed_havePointsInColorsOfTheirGroups()
    {
        var points = Timeline(
            new(TransactionStatus.Dispensing, Start),
            new(TransactionStatus.DispenseUnknown, Start),
            new(TransactionStatus.Reversed, Start)).FindAll(".rz-timeline-point");

        points[0].ClassList.ShouldContain("rz-timeline-point-info");
        points[1].ClassList.ShouldContain("rz-timeline-point-warning");
        points[2].ClassList.ShouldContain("status-closed-point");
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
