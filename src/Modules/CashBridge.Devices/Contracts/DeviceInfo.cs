using CashBridge.SharedKernel;

namespace CashBridge.Devices.Contracts;

/// <summary>
/// What other modules may know about a device. <paramref name="IsActive"/> is false also when its operator is suspended.
/// A device that is not active starts nothing new, but may finish what it has already started.
/// </summary>
public sealed record DeviceInfo(
    DeviceId Id,
    ParticipantId OperatorId,
    string OperatorName,
    DeviceType Type,
    string Address,
    DeviceCapabilities Capabilities,
    IReadOnlyList<Currency> Currencies,
    bool IsActive);
