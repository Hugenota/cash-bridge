using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Devices.Contracts;

/// <summary>The device took the command over. From now on cash may be paid out.</summary>
[EventName("devices.dispense_claimed")]
public sealed record DispenseClaimed(Guid CommandId, TransactionId TransactionId, DeviceId DeviceId) : IIntegrationEvent;

/// <summary>The command was taken back before the device took it over. No cash will be paid out.</summary>
[EventName("devices.dispense_withdrawn")]
public sealed record DispenseWithdrawn(Guid CommandId, TransactionId TransactionId, DeviceId DeviceId) : IIntegrationEvent;

/// <summary>
/// The first signed result, which is binding. <paramref name="Dispensed"/> is zero when no cash left the device, and may
/// differ from the ordered amount in both directions. <paramref name="Retracted"/> is the part of it that the device took
/// back, because nobody collected it, and null when there was none. <paramref name="JournalSequence"/> is the number of the
/// entry that proves it.
/// </summary>
[EventName("devices.dispense_reported")]
public sealed record DispenseReported(
    Guid CommandId,
    TransactionId TransactionId,
    DeviceId DeviceId,
    Money Dispensed,
    long? JournalSequence = null,
    Money? Retracted = null) : IIntegrationEvent;

/// <summary>
/// A signed result that cannot be true together with what is already known: it differs from the binding one, or the device
/// never took the command over. It changes nothing by itself, but the proof is stored.
/// </summary>
[EventName("devices.dispense_contradicted")]
public sealed record DispenseContradicted(
    Guid CommandId, TransactionId TransactionId, DeviceId DeviceId, Money Dispensed, long? JournalSequence = null) : IIntegrationEvent;
