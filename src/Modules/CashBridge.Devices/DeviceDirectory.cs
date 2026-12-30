using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Devices;

internal sealed class DeviceDirectory(DevicesDbContext context, IParticipantDirectory participants) : IDeviceDirectory
{
    public async Task<DeviceInfo?> FindAsync(DeviceId id, CancellationToken cancellationToken)
    {
        if (await context.Devices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, cancellationToken) is not { } device)
        {
            return null;
        }

        // An operator is never deleted.
        var owner = (await participants.FindAsync(device.OperatorId, cancellationToken))!;

        return new DeviceInfo(
            device.Id,
            device.OperatorId,
            owner.Name,
            device.Type,
            device.Address,
            device.Capabilities,
            device.Currencies,
            IsActive: device.State == DeviceState.Active && owner.IsActive);
    }
}
