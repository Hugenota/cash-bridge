using System.Text.Json;
using System.Text.Json.Serialization;
using CashBridge.Simulators.Device.Cash;

namespace CashBridge.Simulators.Device.Journal;

[JsonConverter(typeof(JsonStringEnumConverter<EntryType>))]
internal enum EntryType
{
    /// <summary>The cassettes were filled. The notes are all that they contain now.</summary>
    CassettesLoaded,

    /// <summary>The device is about to take a command over. Written first, so the attempt can be repeated after a restart.</summary>
    ClaimAttempt,

    /// <summary>The server did not give the command. No cash may leave the device.</summary>
    ClaimRefused,

    /// <summary>The notes are about to leave the device. Without a result after it nobody knows whether they did.</summary>
    DispenseIntent,

    /// <summary>What left the device. The server gets exactly this entry.</summary>
    DispenseResult,
}

internal sealed record Money(long MinorUnits, string Currency);

/// <summary>One line of the journal. The journal itself fills in the first three fields.</summary>
internal sealed record JournalEntry
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public long Sequence { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>SHA-256 of the entry before this one, so no entry can be removed or moved without a trace.</summary>
    public string PreviousHash { get; init; } = "";

    public required EntryType Type { get; init; }

    public Guid? CommandId { get; init; }

    public Guid? TransactionId { get; init; }

    public Guid? DeviceId { get; init; }

    public Money? Amount { get; init; }

    public Money? Dispensed { get; init; }

    public Notes? Notes { get; init; }

    /// <summary>The part of <see cref="Dispensed"/> that nobody took, so it is in the device again. Missing when there is none.</summary>
    public Money? Retracted { get; init; }

    public Notes? RetractedNotes { get; init; }

    /// <summary>The Idempotency-Key of the claim.</summary>
    public string? AttemptKey { get; init; }

    public DateTimeOffset? ClaimDeadline { get; init; }
}
