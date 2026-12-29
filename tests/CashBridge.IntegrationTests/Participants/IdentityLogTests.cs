using System.Collections.Concurrent;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.Participants;

public sealed class IdentityLogTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Fact]
    public async Task Logs_ofLoginAndTokens_containNoSecretEvenInDetail()
    {
        using var log = new RecordingLoggerProvider();
        var settings = Extras();
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
        settings["Logging:LogLevel:OpenIddict"] = "Trace";
        await using var host = Host(settings, services: services => services.AddLogging(logging => logging.AddProvider(log)));
        using var browser = Browser(host);
        var session = new BackOfficeSession(browser);
        const string wrongPassword = "a-mistyped-password";

        (await session.LogInAsync("olga", wrongPassword)).Dispose();
        var tokens = await session.SignInAsync("olga", StaffPassword);
        var partner = await TokenAsync(browser, TestIdentity.BankClientId, TestIdentity.BankSecret);

        log.Messages.ShouldNotBeEmpty();
        foreach (var secret in new[]
        {
            wrongPassword, StaffPassword, TestIdentity.BankSecret, TestIdentity.BackOfficeSecret, partner,
            tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!,
        })
        {
            var leak = log.Messages.FirstOrDefault(message => message.Contains(secret, StringComparison.Ordinal));
            leak.ShouldBeNull();
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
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
}
