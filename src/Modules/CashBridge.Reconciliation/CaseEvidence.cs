namespace CashBridge.Reconciliation;

/// <summary>One thing that a person has to look at. The database refuses to change or delete it.</summary>
internal sealed class CaseEvidence
{
    /// <summary>The journal of the device cannot be trusted any more. All other reasons come from the transaction.</summary>
    public const string JournalBroken = "JournalBroken";

    public required Guid CaseId { get; init; }

    /// <summary>The position in the case, starting from 1.</summary>
    public required int Number { get; init; }

    public required string Reason { get; init; }

    /// <summary>The line in the history of the transaction that says it.</summary>
    public int? TransactionSequence { get; init; }

    /// <summary>For a broken journal: why, and from which entry.</summary>
    public string? Detail { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }
}
