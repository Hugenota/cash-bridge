using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests;

public sealed class TestClockTests
{
    [Fact]
    public async Task AdvanceAndSettle_otherThreadsUseTheClock_noTickIsLost()
    {
        const int Seconds = 5_000;
        var clock = new FakeTimeProvider();
        var ticks = 0;
        await using var ticker = clock.CreateTimer(_ =>
        {
            ticks++;
            // Long enough for the clock to move in the meantime.
            Thread.SpinWait(500);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        using var stop = new CancellationTokenSource();
        var others = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var timer = clock.CreateTimer(_ => { }, null, TimeSpan.FromDays(1), Timeout.InfiniteTimeSpan);
            }
        })).ToArray();

        for (var second = 0; second < Seconds; second++)
        {
            clock.AdvanceAndSettle(TimeSpan.FromSeconds(1));
        }

        await stop.CancelAsync();
        await Task.WhenAll(others);
        ticks.ShouldBe(Seconds);
    }
}
