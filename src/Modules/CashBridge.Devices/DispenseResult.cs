using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>
/// A proof: exactly the bytes that the device signed. Rows are only added. One result of a command is binding, all the
/// others contradict it.
/// </summary>
internal sealed class DispenseResult
{
    public long Id { get; private init; }

    public required Guid CommandId { get; init; }

    /// <summary>The key that verifies <see cref="Signature"/>, see <see cref="DeviceKey"/>.</summary>
    public required string KeyId { get; init; }

    public required byte[] Entry { get; init; }

    public required byte[] Signature { get; init; }

    public required Money Dispensed { get; init; }

    public required long? RetractedMinorUnits { get; init; }

    public required bool IsBinding { get; init; }

    public required DateTimeOffset ReceivedAt { get; init; }
}
