using CashBridge.Simulators.Device.Cash;

namespace CashBridge.Simulators.Device.Journal;

/// <summary>
/// What the entries add up to. It is not stored anywhere else, so it cannot disagree with them. The device does one thing at
/// a time, so there is at most one open claim and one open intent.
/// </summary>
internal sealed record JournalState
{
    /// <summary>What should be in the cassettes. Notes of an open intent are counted as gone.</summary>
    public Notes Cassettes { get; private init; } = Notes.None;

    /// <summary>What should be in the box with the notes that nobody took.</summary>
    public Notes TakenBack { get; private init; } = Notes.None;

    public JournalEntry? OpenClaim { get; private init; }

    public JournalEntry? OpenIntent { get; private init; }

    /// <summary>Results without an answer of the server, the oldest first.</summary>
    public IReadOnlyList<JournalEntry> UnsentResults { get; private init; } = [];

    /// <summary>The number of the last attempt to take a command over.</summary>
    public long LastClaim { get; private init; }

    /// <summary>Whether the server still waits for something that only this device can say.</summary>
    public bool IsUnfinished => OpenClaim is not null || OpenIntent is not null || UnsentResults.Count > 0;

    public JournalState After(JournalEntry entry) => entry.Type switch
    {
        EntryType.CassettesLoaded => this with { Cassettes = entry.Notes!, TakenBack = Notes.None },
        EntryType.ClaimAttempt => this with { OpenClaim = entry, LastClaim = entry.Sequence },
        EntryType.ClaimRefused => this with { OpenClaim = null },
        EntryType.DispenseIntent => this with { OpenClaim = null, OpenIntent = entry, Cassettes = Cassettes.Minus(entry.Notes!) },
        EntryType.DispenseResult => this with
        {
            OpenClaim = null,
            OpenIntent = null,
            Cassettes = Cassettes.Plus(OpenIntent?.Notes ?? Notes.None).Minus(entry.Notes!),
            TakenBack = TakenBack.Plus(entry.RetractedNotes ?? Notes.None),
            UnsentResults = [.. UnsentResults, entry],
        },
        _ => throw new ArgumentOutOfRangeException(nameof(entry)),
    };

    public JournalState AfterAnswer(long sequence) =>
        this with { UnsentResults = [.. UnsentResults.Where(entry => entry.Sequence != sequence)] };
}
