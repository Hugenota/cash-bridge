using System.Security.Cryptography;
using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Devices;

/// <summary>
/// How far the server has received the journal of a device. The first entry that does not fit ends it for good. Only a device
/// that was registered again may start another one, and the old one stays.
/// </summary>
internal sealed class DeviceJournal : AggregateRoot
{
    private DeviceJournal()
    {
    }

    public Guid Id { get; private init; }

    public DeviceId DeviceId { get; private init; }

    public DateTimeOffset StartedAt { get; private init; }

    public bool IsCurrent { get; private set; }

    /// <summary>The key of the last accepted entry. Another key means that the device was registered again since then.</summary>
    public string KeyId { get; private set; } = null!;

    public long LastSequence { get; private set; }

    /// <summary>SHA-256 of the last entry in hex. The next entry has to name it.</summary>
    public string LastHash { get; private set; } = null!;

    public long? BrokenFrom { get; private set; }

    public string? BreakReason { get; private set; }

    public DateTimeOffset? BrokenAt { get; private set; }

    public static DeviceJournal Start(DeviceId device, string keyId, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        DeviceId = device,
        StartedAt = now,
        IsCurrent = true,
        KeyId = keyId,
        LastHash = HashOf([]),
    };

    public static string HashOf(byte[] entry) => Convert.ToHexStringLower(SHA256.HashData(entry));

    public void Add(long sequence, byte[] entry, string keyId) => (LastSequence, LastHash, KeyId) = (sequence, HashOf(entry), keyId);

    /// <summary>The first break counts. Later ones say nothing new.</summary>
    public void Break(long from, string reason, DateTimeOffset now)
    {
        if (BrokenFrom is null)
        {
            (BrokenFrom, BreakReason, BrokenAt) = (from, reason, now);
            Raise(new JournalBroken(DeviceId, from, reason));
        }
    }

    public void Replace(DateTimeOffset now)
    {
        Break(LastSequence + 1, JournalBreakReasons.Replaced, now);
        IsCurrent = false;
    }
}

/// <summary>A received entry: exactly the bytes that the device signed. Rows are only added.</summary>
internal sealed class JournalEntry
{
    public required Guid JournalId { get; init; }

    public required long Sequence { get; init; }

    public required string Type { get; init; }

    /// <summary>Null also for the command of another device, whose journal this device goes on with.</summary>
    public required Guid? CommandId { get; init; }

    /// <summary>The key that verifies <see cref="Signature"/>, see <see cref="DeviceKey"/>.</summary>
    public required string KeyId { get; init; }

    public required byte[] Entry { get; init; }

    public required byte[] Signature { get; init; }

    public required DateTimeOffset ReceivedAt { get; init; }
}
