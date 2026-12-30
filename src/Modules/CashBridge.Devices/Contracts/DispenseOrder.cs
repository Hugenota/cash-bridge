using CashBridge.SharedKernel;

namespace CashBridge.Devices.Contracts;

/// <summary>
/// An order to pay out cash. The caller gives <paramref name="CommandId"/> and saves it before the first call, so a repeated
/// order is recognized. <paramref name="ClaimDeadline"/> is the last moment when the device may take the command over.
/// </summary>
public sealed record DispenseOrder(
    Guid CommandId, TransactionId TransactionId, DeviceId DeviceId, Money Amount, DateTimeOffset ClaimDeadline);
