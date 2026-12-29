using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.Infrastructure;

/// <summary>
/// Collects every log and trace at the most detailed level, so a test can prove that a secret is in none of them.
/// Traces of the whole test process are included, which makes the check only stricter.
/// </summary>
public sealed class CapturedTelemetry : ILoggerProvider, ILogger
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly ConcurrentQueue<string> _traces = new();

    public CapturedTelemetry()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _traces.Enqueue(string.Join(' ',
                activity.TagObjects.Concat(activity.Events.SelectMany(e => e.Tags)).Concat(activity.Baggage.Select(b => new KeyValuePair<string, object?>(b.Key, b.Value)))
                    .Select(tag => $"{tag.Key}={tag.Value}").Prepend(activity.DisplayName))),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyCollection<string> Logs => _logs;

    public IReadOnlyCollection<string> Traces => _traces;

    /// <summary>Fails when nothing was collected, because then the check would prove nothing.</summary>
    public void ShouldNotContain(params string[] secrets)
    {
        _logs.ShouldNotBeEmpty();
        _traces.ShouldNotBeEmpty();
        _logs.Concat(_traces)
            .Where(line => secrets.Any(secret => line.Contains(secret, StringComparison.OrdinalIgnoreCase)))
            .ShouldBeEmpty();
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        _logs.Enqueue($"scope: {state}");

        return null;
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _logs.Enqueue($"{formatter(state, exception)} {exception}");

    public void Dispose() => _listener.Dispose();
}
