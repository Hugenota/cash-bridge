namespace CashBridge.Devices.Contracts;

public sealed record DeviceCapabilities(bool CanDispense, bool CanAccept, bool CanDisplayCode);
