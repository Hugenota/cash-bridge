using System.Text.Json.Serialization;
using CashBridge.Ui;

namespace CashBridge.BackOffice.Platform;

/// <summary>An amount in minor units, for example grosz or cent.</summary>
public sealed record Money(long MinorUnits, string Currency);

/// <summary>One page of the list. The total counts all transactions that match.</summary>
public sealed record TransactionPage(IReadOnlyList<TransactionItem> Items, int Total);

public record TransactionItem
{
    public required Guid Id { get; init; }

    [JsonConverter(typeof(JsonStringEnumConverter<TransactionStatus>))]
    public required TransactionStatus Status { get; init; }

    public required Money Amount { get; init; }

    /// <summary>Null as long as nobody knows it. It never means zero.</summary>
    public required Money? DispensedAmount { get; init; }

    public required Guid DeviceId { get; init; }

    public required Guid ProviderId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record TransactionDetails : TransactionItem
{
    /// <summary>What the ATM took back after nobody collected it. Null when it did not say so.</summary>
    public Money? RetractedAmount { get; init; }

    public string? HoldReference { get; init; }

    public Guid? CommandId { get; init; }

    public Guid? ProviderOperationId { get; init; }

    public int ProviderAttempts { get; init; }

    public DateTimeOffset? NextProviderAttemptAt { get; init; }

    /// <summary>From the oldest to the newest.</summary>
    public required IReadOnlyList<HistoryEntry> History { get; init; }
}

public sealed record HistoryEntry
{
    public int Sequence { get; init; }

    public required string Name { get; init; }

    [JsonConverter(typeof(JsonStringEnumConverter<TransactionStatus>))]
    public required TransactionStatus To { get; init; }

    /// <summary>"system", "client:" with the identifier of an API client, "staff:" with an employee, or "device:" with the identifier of an ATM.</summary>
    public required string Actor { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public Money? Amount { get; init; }

    /// <summary>What the ATM took back. Null when the entry does not say so.</summary>
    public Money? Retracted { get; init; }

    /// <summary>The entry in the journal of the ATM that says the same.</summary>
    public long? JournalSequence { get; init; }

    public string? Reason { get; init; }
}

public sealed record TransactionCounts(IReadOnlyDictionary<string, int> Counts);

public sealed record Device(Guid Id, Guid OperatorId, string Address);

public sealed record Participant(Guid Id, string Name, string Type, string? ClientId);
