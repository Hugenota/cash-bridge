namespace CashBridge.Devices;

/// <summary>A decision of an administrator about a device. <see cref="Action"/> is the name in the record of changes.</summary>
internal sealed record DeviceChange(string Action, DeviceState To, params DeviceState[] From)
{
    public static readonly DeviceChange Suspend = new("suspended", DeviceState.Suspended, DeviceState.Active);
    public static readonly DeviceChange Activate = new("activated", DeviceState.Active, DeviceState.Suspended);
    public static readonly DeviceChange RevokeKey = new("key_revoked", DeviceState.Pending, DeviceState.Active, DeviceState.Suspended);
    public static readonly DeviceChange Retire =
        new("retired", DeviceState.Retired, DeviceState.Pending, DeviceState.Active, DeviceState.Suspended);

    public bool EndsAccess => To is DeviceState.Pending or DeviceState.Retired;
}
