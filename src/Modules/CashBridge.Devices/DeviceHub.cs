using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace CashBridge.Devices;

/// <summary>
/// Rings a bell at a device that there is a command to fetch. A lost or repeated ring does no harm, because the device also
/// asks on its own. The hub has no methods for devices to call.
/// </summary>
internal sealed class DeviceHub(DeviceConnections connections) : Hub
{
    /// <summary>
    /// The only message. It carries the identifier of the command and nothing else: no amount, no address, nothing worth
    /// listening to.
    /// </summary>
    public const string CommandAvailable = "CommandAvailable";

    public static string GroupOf(Guid device) => device.ToString();

    public override async Task OnConnectedAsync()
    {
        var device = Context.User!.GetDeviceId();
        connections.Add(Context, device, Context.User!.GetTokenEnd());
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupOf(device.Value));
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context);

        return Task.CompletedTask;
    }
}
