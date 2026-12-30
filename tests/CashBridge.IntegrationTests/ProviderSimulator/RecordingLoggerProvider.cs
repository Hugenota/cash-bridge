using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>Keeps every log message, including scopes and exceptions, to check what the logs reveal.</summary>
internal sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Messages { get; } = [];

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        Messages.Enqueue(state.ToString()!);

        return null;
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Enqueue($"{formatter(state, exception)} {exception}");

    public void Dispose()
    {
    }
}
