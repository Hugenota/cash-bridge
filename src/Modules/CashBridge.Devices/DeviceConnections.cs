using System.Collections.Concurrent;
using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.Devices;

/// <summary>
/// The open connections of this instance. A connection is checked only when it opens, so every ten seconds this worker closes
/// the ones whose device or operator was suspended, or whose token has ended.
/// </summary>
internal sealed partial class DeviceConnections(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<DeviceConnections> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, Connection> _open = new();

    public void Add(HubCallerContext context, DeviceId device, DateTimeOffset tokenEnds) =>
        _open[context.ConnectionId] = new Connection(context, device, tokenEnds);

    public void Remove(HubCallerContext context) => _open.TryRemove(context.ConnectionId, out _);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CloseEndedAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailure(exception);
            }
        }
    }

    private async Task CloseEndedAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<IDeviceDirectory>();
        foreach (var connections in _open.Values.GroupBy(connection => connection.Device))
        {
            var active = await devices.FindAsync(connections.Key, cancellationToken) is { IsActive: true };
            foreach (var connection in connections.Where(connection => !active || connection.TokenEnds <= clock.GetUtcNow()))
            {
                connection.Context.Abort();
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Connections of devices were not checked. The next attempt is in ten seconds")]
    private partial void LogFailure(Exception exception);

    private sealed record Connection(HubCallerContext Context, DeviceId Device, DateTimeOffset TokenEnds);
}
