using System.Text.Json.Serialization;

namespace CashBridge.BackOffice.Platform;

[JsonConverter(typeof(JsonStringEnumConverter<CaseStatus>))]
public enum CaseStatus
{
    /// <summary>Waits for a proposal.</summary>
    Open,

    /// <summary>Waits for another person.</summary>
    Proposed,

    /// <summary>The approved decision is being carried out.</summary>
    Approved,
    Closed,
}

[JsonConverter(typeof(JsonStringEnumConverter<DecisionKind>))]
public enum DecisionKind
{
    CashDispensed,
    NothingDispensed,
    SettledOutside,
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalStatus>))]
public enum ProposalStatus
{
    Waiting,
    Withdrawn,
    Rejected,
    Approved,

    /// <summary>New evidence came first, so the decision was not carried out.</summary>
    Outdated,
}

/// <summary>One page of the list. The total counts all cases of this kind, open or closed.</summary>
public sealed record CaseList(IReadOnlyList<CaseItem> Items, int Total);

public record CaseItem
{
    public required Guid Id { get; init; }

    public required Guid TransactionId { get; init; }

    public required Guid DeviceId { get; init; }

    /// <summary>A name from the API. The screen shows an unknown one as it is.</summary>
    public required string Reason { get; init; }

    public required CaseStatus Status { get; init; }

    /// <summary>What the customer asked for.</summary>
    public required Money Amount { get; init; }

    public required DateTimeOffset OpenedAt { get; init; }

    public required DateTimeOffset? ClosedAt { get; init; }
}

public sealed record CaseDetails : CaseItem
{
    public required Guid ProviderId { get; init; }

    /// <summary>Goes back unchanged with every step, so nobody decides on what they have not seen.</summary>
    public required string Version { get; init; }

    public required IReadOnlyList<DecisionKind> AllowedDecisions { get; init; }

    public required PlatformEvidence Platform { get; init; }

    /// <summary>Null when the ATM got no command.</summary>
    public required JournalEvidence? Journal { get; init; }

    public required BankEvidence Bank { get; init; }

    public required IReadOnlyList<CaseEvidence> Evidence { get; init; }

    /// <summary>From the oldest to the newest.</summary>
    public required IReadOnlyList<Proposal> Proposals { get; init; }

    /// <summary>The proposal that closed the case. Null when a signed result did.</summary>
    public Guid? DecisionId { get; init; }

    /// <summary>The journal entry that closed the case.</summary>
    public long? JournalSequence { get; init; }
}

/// <summary>What the ATM reported. Amounts are null as long as nobody knows them. They never mean zero.</summary>
public sealed record PlatformEvidence(bool IsClaimed, Money? Dispensed, Money? Retracted);

/// <param name="IsIntact">False when the journal was damaged or replaced.</param>
/// <param name="IsTraceMissing">The ATM took the command, but its journal says nothing about it. This proves nothing.</param>
/// <param name="Entries">In the order of the journal.</param>
public sealed record JournalEvidence(bool IsIntact, bool IsTraceMissing, IReadOnlyList<JournalEntry> Entries);

public sealed record JournalEntry(long Sequence, string Type, Money? Dispensed, Money? Retracted, DateTimeOffset ReceivedAt);

/// <param name="Held">The last known hold. The bank does not tell when a hold ends.</param>
/// <param name="Captured">What the bank took from the account.</param>
/// <param name="Refusal">The code of the last refusal.</param>
public sealed record BankEvidence(Money? Held, Money? Captured, string? Refusal);

public sealed record CaseEvidence(int Number, string Reason, int? TransactionSequence, string? Detail, DateTimeOffset OccurredAt)
{
    public const string JournalBroken = "JournalBroken";
}

public sealed record Proposal
{
    public required Guid Id { get; init; }

    public required DecisionKind Decision { get; init; }

    public Money? Dispensed { get; init; }

    public required string Justification { get; init; }

    public required ProposalStatus Status { get; init; }

    /// <summary>The same as "sub" in the token. Names can repeat.</summary>
    public required string AuthorId { get; init; }

    public required string AuthorName { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Null when new evidence ended it.</summary>
    public string? EndedById { get; init; }

    public string? EndedByName { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? EndReason { get; init; }
}

/// <summary>One step of a person. A repeated request with the same key changes nothing more.</summary>
/// <param name="Name">The last part of the address.</param>
/// <param name="Body">What the API gets.</param>
/// <param name="Key">New for every step, and the same when the step is sent again.</param>
public sealed record CaseStep(string Name, object Body, Guid Key);

/// <summary>The case after the step, or the code of the refusal.</summary>
public sealed record CaseAnswer(CaseDetails? Case, string? Refusal);
