using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Devices.Contracts;

/// <summary>
/// The journal of a device cannot be trusted from the entry <paramref name="FromSequence"/>. What was received before stays
/// a proof. Raised once for a journal. <paramref name="Reason"/> is one of <see cref="JournalBreakReasons"/>.
/// </summary>
[EventName("devices.journal_broken")]
public sealed record JournalBroken(DeviceId DeviceId, long FromSequence, string Reason) : IIntegrationEvent;

public static class JournalBreakReasons
{
    /// <summary>An entry is not signed with the current key of the device.</summary>
    public const string SignatureInvalid = "signature_invalid";

    /// <summary>A signed entry cannot be read.</summary>
    public const string EntryInvalid = "entry_invalid";

    /// <summary>A number is missing between two entries.</summary>
    public const string SequenceGap = "sequence_gap";

    /// <summary>An entry does not follow the one that was received before it.</summary>
    public const string ChainBroken = "chain_broken";

    /// <summary>A known number came back with other content, for example because an old copy of the journal was restored.</summary>
    public const string Conflict = "conflict";

    /// <summary>The device itself has found that its journal was changed, or that a part of it is gone.</summary>
    public const string ReportedByDevice = "reported_by_device";

    /// <summary>The device was registered again and started a new journal. Entries that had not been sent are lost.</summary>
    public const string Replaced = "replaced";
}
