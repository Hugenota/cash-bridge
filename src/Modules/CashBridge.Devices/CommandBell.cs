using System.Threading.Channels;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.Devices;

/// <summary>
/// Sends the rings in the background, so whoever orders a command never waits for the network. Rings are only in memory:
/// after a crash the device finds its command by asking.
/// </summary>
internal sealed partial class CommandBell(IHubContext<DeviceHub> hub, ILogger<CommandBell> logger) : BackgroundService
{
    private readonly Channel<(DeviceId Device, Guid Command)> _rings = Channel.CreateBounded<(DeviceId, Guid)>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Ring(DeviceId device, Guid command) => _rings.Writer.TryWrite((device, command));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (device, command) in _rings.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await hub.Clients.Group(DeviceHub.GroupOf(device.Value)).SendAsync(DeviceHub.CommandAvailable, command, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailure(exception, command);
            }
        }
    }

    [LoggerMessage(LogLevel.Warning, "The device was not notified about command {CommandId}. It will find it by asking")]
    private partial void LogFailure(Exception exception, Guid commandId);
}
