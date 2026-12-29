using CashBridge.SharedKernel;

namespace CashBridge.Devices.Contracts;

public interface IDeviceDirectory
{
    /// <summary>Returns the current state from the database, or null when there is no such device.</summary>
    Task<DeviceInfo?> FindAsync(DeviceId id, CancellationToken cancellationToken);
}
