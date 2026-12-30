using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CashBridge.ComponentTests;

public sealed class LoggingTests
{
    // On these levels SignalR logs everything that people type on a page: a PIN, a registration code, a pasted QR code.
    [Theory]
    [InlineData("Default")]
    [InlineData("Microsoft.AspNetCore")]
    public async Task DetailedLogs_enabled_stillOmitWhatPeopleType(string category)
    {
        var services = new ServiceCollection();
        var settings = new ConfigurationBuilder().AddInMemoryCollection([new($"LogLevel:{category}", "Trace")]).Build();
        services.AddLogging(logging => logging.AddConfiguration(settings).AddConsole());
        services.AddCashBridgeUi();
        await using var provider = services.BuildServiceProvider();
        var logs = provider.GetRequiredService<ILoggerFactory>();

        var dispatcher = logs.CreateLogger("Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher");
        dispatcher.IsEnabled(LogLevel.Debug).ShouldBeFalse();
        dispatcher.IsEnabled(LogLevel.Error).ShouldBeTrue();
        logs.CreateLogger("Microsoft.AspNetCore.Routing").IsEnabled(LogLevel.Trace).ShouldBeTrue();
    }
}
