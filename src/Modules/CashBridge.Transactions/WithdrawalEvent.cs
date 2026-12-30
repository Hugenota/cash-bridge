using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Transactions;

/// <summary>
/// One line of the history of a withdrawal: who did what and when. The database refuses to change or delete it.
/// When <see cref="From"/> equals <see cref="To"/>, the line is evidence that did not change the state.
/// </summary>
internal sealed class WithdrawalEvent
{
    public required TransactionId WithdrawalId { get; init; }

    /// <summary>The position in the history of this withdrawal, starting from 1.</summary>
    public required int Sequence { get; init; }

    public required string Name { get; init; }

    public required WithdrawalStatus From { get; init; }

    public required WithdrawalStatus To { get; init; }

    /// <summary>The API client, the device, the employee, or "system".</summary>
    public required string Actor { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>The amount reported by the device.</summary>
    public Money? Amount { get; init; }

    /// <summary>The code with which the provider refused.</summary>
    public string? Reason { get; init; }

    /// <summary>The part of <see cref="Amount"/> that the device took back.</summary>
    public Money? Retracted { get; init; }

    /// <summary>The entry in the journal of the device that proves the amount.</summary>
    public long? JournalSequence { get; init; }
}
