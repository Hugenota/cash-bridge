using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>
/// The entry of the device's journal that says how much cash left the device. The journal may add fields that are not read
/// here. The time comes from the clock of the device, so it never decides about anything.
/// <paramref name="Retracted"/> is the part of <paramref name="Dispensed"/> that the device took back, because nobody collected it.
/// </summary>
internal sealed record DispenseResultEntry(
    long Sequence,
    string Type,
    Guid CommandId,
    TransactionId TransactionId,
    DeviceId DeviceId,
    Money Dispensed,
    DateTimeOffset OccurredAt,
    Money? Retracted = null)
{
    public const string TypeName = "DispenseResult";

    /// <summary>Zero says the same as a missing field.</summary>
    public long? RetractedMinorUnits => Retracted is { MinorUnits: > 0 } retracted ? retracted.MinorUnits : null;

    /// <summary>Returns null when the bytes are not a complete entry. Call it only after the signature has been verified.</summary>
    public static DispenseResultEntry? Read(byte[] bytes) =>
        SignedJson.Read<DispenseResultEntry>(bytes) is { Sequence: > 0, Type: TypeName, Dispensed.MinorUnits: >= 0 } entry
        && (entry.Retracted is not { } retracted
            || (retracted.Currency == entry.Dispensed.Currency && retracted.MinorUnits >= 0 && retracted.MinorUnits <= entry.Dispensed.MinorUnits))
            ? entry
            : null;
}
