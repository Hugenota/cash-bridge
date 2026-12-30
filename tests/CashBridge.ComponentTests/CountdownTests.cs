using Bunit;
using CashBridge.Ui.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.ComponentTests;

public sealed class CountdownTests : UiTestContext
{
    private readonly FakeTimeProvider _clock = new();
    private int _finished;

    public CountdownTests() => Services.AddSingleton<TimeProvider>(_clock);

    [Theory]
    [InlineData(95, "1:35")]
    [InlineData(5, "0:05")]
    [InlineData(0, "0:00")]
    [InlineData(-10, "0:00")]
    public void Countdown_displayed_showsMinutesAndSeconds(int secondsLeft, string expected) =>
        Countdown(secondsLeft).Find("[role=timer]").TextContent.ShouldBe(expected);

    [Fact]
    public void Second_passed_isTakenAway()
    {
        var countdown = Countdown(95);

        _clock.Advance(TimeSpan.FromSeconds(1));

        countdown.WaitForAssertion(() => countdown.Find("[role=timer]").TextContent.ShouldBe("1:34"));
    }

    [Fact]
    public void Time_ended_isReportedOnce()
    {
        var countdown = Countdown(2);

        for (var second = 0; second < 5; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        countdown.WaitForAssertion(() => _finished.ShouldBe(1));
        countdown.Find("[role=timer]").TextContent.ShouldBe("0:00");
    }

    [Fact]
    public async Task Countdown_removed_stopsReporting()
    {
        Countdown(2);

        await DisposeComponentsAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));

        _finished.ShouldBe(0);
    }

    private IRenderedComponent<Countdown> Countdown(int secondsLeft) => Render<Countdown>(parameters => parameters
        .Add(countdown => countdown.Until, _clock.GetUtcNow().AddSeconds(secondsLeft))
        .Add(countdown => countdown.OnFinished, () => _finished++));
}
