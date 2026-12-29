using CashBridge.Participants.Contracts;

namespace CashBridge.Devices.Contracts;

public static class DevicePolicies
{
    /// <summary>
    /// A device that is active, and so is its operator. Both are read from the database on every request. Use it for
    /// everything except the result of an operation, which <see cref="AccessPolicies.Device"/> also lets a suspended device report.
    /// </summary>
    public const string ActiveDevice = "device.active";
}
