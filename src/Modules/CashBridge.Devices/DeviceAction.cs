using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>One change of a device: who, what, and when. Rows are only added, and never contain a code or a key.</summary>
internal sealed class DeviceAction(DateTimeOffset at, DeviceId deviceId, string actor, string action)
{
    /// <summary>The actor when the device itself registers or replaces its key.</summary>
    public const string ByDevice = "device";

    /// <summary>The actor when the server suspends a device whose journal cannot be trusted.</summary>
    public const string ByServer = "server";

    /// <summary>The device has exchanged a code from an administrator for access.</summary>
    public const string Registered = "registered";

    public long Id { get; private init; }

    public DateTimeOffset At { get; private init; } = at;

    public DeviceId DeviceId { get; private init; } = deviceId;

    public string Actor { get; private init; } = actor;

    public string Action { get; private init; } = action;
}
