using CashBridge.Simulators.Device.Engine;
using CashBridge.Simulators.Device.Journal;
using Microsoft.AspNetCore.SignalR.Client;

namespace CashBridge.Simulators.Device.Platform;

/// <summary>Listens to the hub and wakes the engine. Nothing depends on it: a lost message costs only a moment.</summary>
internal sealed partial class CommandListener(
    DeviceOptions options,
    IdentityStore identities,
    DeviceTokens tokens,
    AtmEngine engine,
    IHttpMessageHandlerFactory handlers,
    TimeProvider clock,
    ILogger<CommandListener> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (options.ListensToHub)
        {
            if (identities.Current is not null)
            {
                await ListenAsync(stoppingToken);
            }

            await Task.Delay(RetryDelay, clock, stoppingToken);
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(options.CashBridge, "hubs/device"), http =>
            {
                http.AccessTokenProvider = async () => await tokens.GetAsync(cancellationToken);
                // The same handler as for tokens: it follows no redirects and learns the time of the server.
                http.HttpMessageHandlerFactory = _ => handlers.CreateHandler(DeviceTokens.HttpClientName);
            })
            .Build();
        connection.On<Guid>("CommandAvailable", _ => engine.Wake());
        connection.Closed += _ =>
        {
            closed.TrySetResult();

            return Task.CompletedTask;
        };
        try
        {
            await connection.StartAsync(cancellationToken);
            LogConnected();
            await closed.Task.WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotConnected(exception.Message);
        }
    }

    [LoggerMessage(LogLevel.Information, "Listening for commands")]
    private partial void LogConnected();

    [LoggerMessage(LogLevel.Information, "Not listening for commands, the device asks on its own: {Reason}")]
    private partial void LogNotConnected(string reason);
}
