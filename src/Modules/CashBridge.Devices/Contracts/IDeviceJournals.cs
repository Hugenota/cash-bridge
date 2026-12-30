using CashBridge.SharedKernel;

namespace CashBridge.Devices.Contracts;

public interface IDeviceJournals
{
    /// <summary>What the journal of the device says about a command, or null when there is no such command.</summary>
    Task<CommandJournal?> FindAsync(Guid commandId, CancellationToken cancellationToken);
}

/// <summary>
/// For a person who has to decide. A missing entry never proves that no cash came out: the entry may be on its way, or the
/// device may have lost it. <paramref name="IsIntact"/> is false when the journal was broken or replaced since the command
/// was ordered. <paramref name="Entries"/> are in the order of the journal.
/// </summary>
public sealed record CommandJournal(bool IsIntact, IReadOnlyList<CommandJournalEntry> Entries);

/// <summary>
/// <paramref name="Type"/> is for example <c>ClaimAttempt</c>, <c>DispenseIntent</c> or <c>DispenseResult</c>. Only a result
/// has <paramref name="Dispensed"/>, and only a result with cash that the device took back has <paramref name="Retracted"/>.
/// </summary>
public sealed record CommandJournalEntry(long Sequence, string Type, Money? Dispensed, DateTimeOffset ReceivedAt, Money? Retracted = null);
