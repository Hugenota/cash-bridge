namespace CashBridge.Devices;

internal enum DeviceState
{
    /// <summary>Waits for a key: a new device, or one whose key was revoked.</summary>
    Pending,

    Active,

    /// <summary>Starts nothing new, but may still report the result of an operation that it has started.</summary>
    Suspended,

    /// <summary>Out of use for good.</summary>
    Retired,
}
