using Bunit;
using CashBridge.Ui.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.ComponentTests;

public sealed class TickerTests : UiTestContext
{
    private readonly FakeTimeProvider _clock = new();
    private readonly ErrorLog _log = new();
    private int _ticks;

    public TickerTests()
    {
        Services.AddSingleton<TimeProvider>(_clock);
        Services.AddSingleton<ILogger<Ticker>>(_log);
    }

    // For example a database that is gone for a few seconds. The next tick reads again.
    [Fact]
    public void Tick_failed_isLoggedAndTheNextOneRuns()
    {
        var ticker = Render<Ticker>(parameters => parameters
            .Add(ticker => ticker.Period, TimeSpan.FromSeconds(1))
            .Add(ticker => ticker.OnTick, () =>
            {
                if (++_ticks == 1)
                {
                    throw new InvalidOperationException("The database is gone.");
                }
            }));

        _clock.Advance(TimeSpan.FromSeconds(1));
        ticker.WaitForAssertion(() => _log.Errors.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>());
        _clock.Advance(TimeSpan.FromSeconds(1));

        ticker.WaitForAssertion(() => _ticks.ShouldBe(2));
    }

    [Fact]
    public void ReportOfTheEnd_failed_isRepeated()
    {
        var countdown = Render<Countdown>(parameters => parameters
            .Add(countdown => countdown.Until, _clock.GetUtcNow().AddSeconds(1))
            .Add(countdown => countdown.OnFinished, () =>
            {
                if (++_ticks == 1)
                {
                    throw new InvalidOperationException("The database is gone.");
                }
            }));

        for (var second = 0; second < 4; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        countdown.WaitForAssertion(() => _ticks.ShouldBe(2));
    }

    private sealed class ErrorLog : ILogger<Ticker>
    {
        public List<Exception?> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Errors.Add(exception);
    }
}
