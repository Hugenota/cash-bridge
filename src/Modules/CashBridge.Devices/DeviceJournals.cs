using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CashBridge.Devices;

/// <summary>Receives the journals of devices. A device repeats what it is not sure about, so known entries change nothing.</summary>
internal sealed partial class DeviceJournals(
    DevicesDbContext context, DispenseCommands commands, TimeProvider clock, ILogger<DeviceJournals> logger) : IDeviceJournals
{
    /// <summary>
    /// Takes entries until the first one that does not fit. A result among them counts exactly like one that was reported
    /// on its own, so it also settles a withdrawal whose report never came. <paramref name="report"/> is set when the
    /// device itself does not trust its journal any more, see <see cref="JournalReport"/>. A device whose journal is broken gets no more work: it is suspended.
    /// Only what the device has signed can break its journal. Otherwise a stolen token would be enough to stop the device.
    /// </summary>
    public async Task<JournalAnswer> ReceiveAsync(
        DeviceId device, IReadOnlyList<SignedBytes> entries, SignedBytes? report, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        // One batch at a time, and no change of the key in the meantime.
        await context.Database.ExecuteSqlAsync($"SELECT 1 FROM devices.devices WHERE id = {device.Value} FOR NO KEY UPDATE", cancellationToken);
        if (await context.Keys.AsNoTracking().SingleOrDefaultAsync(k => k.DeviceId == device && k.EndedAt == null, cancellationToken) is not { } key)
        {
            // Access has ended since the request came in.
            return new JournalAnswer(0, JournalErrors.NoKey);
        }

        long? brokenFrom = null;
        if (report is not null)
        {
            if (!key.Verifies(report.Entry, report.Signature))
            {
                LogNotSigned(device.Value);

                return new JournalAnswer(0, CommandErrors.SignatureInvalid);
            }

            if (JournalReport.Read(report.Entry) is not { } statement || statement.DeviceId != device.Value)
            {
                return new JournalAnswer(0, JournalErrors.Invalid);
            }

            brokenFrom = statement.BrokenFrom;
        }

        var journal = await context.Journals.SingleOrDefaultAsync(j => j.DeviceId == device && j.IsCurrent, cancellationToken);
        // Before anything else, because entries that the device has not signed must not suspend it either.
        if (await CheckSignaturesAsync(device, key, entries, cancellationToken) is { } unsigned)
        {
            return new JournalAnswer(journal?.LastSequence ?? 0, unsigned);
        }

        if (journal is not null && entries.Count > 0 && await IsNewStartAsync(journal, key, entries[0].Entry, cancellationToken))
        {
            journal.Replace(clock.GetUtcNow());
            LogBroken(device.Value, journal.BrokenFrom!.Value, journal.BreakReason!);
            // Saved first, because a device has only one current journal.
            await context.SaveChangesAsync(cancellationToken);
            journal = null;
        }

        if (journal is null && entries.Count == 0 && brokenFrom is null)
        {
            return new JournalAnswer(0, null);
        }

        if (journal is null)
        {
            journal = DeviceJournal.Start(device, key.Id, clock.GetUtcNow());
            context.Add(journal);
        }

        var wasBroken = journal.BrokenFrom is not null;
        if (!wasBroken)
        {
            if (await AddAsync(journal, key, entries, cancellationToken) is { } refusal)
            {
                return new JournalAnswer(journal.LastSequence, refusal);
            }

            if (brokenFrom is { } from)
            {
                journal.Break(from, JournalBreakReasons.ReportedByDevice, clock.GetUtcNow());
            }

            if (journal.BrokenFrom is { } position)
            {
                LogBroken(device.Value, position, journal.BreakReason!);
            }
        }

        // An empty request only asks for the position, as a device does that has just been registered again.
        if (journal.BrokenFrom is not null && (entries.Count > 0 || brokenFrom is not null))
        {
            await SuspendAsync(device, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new JournalAnswer(
            journal.LastSequence, journal.BrokenFrom is null ? null : JournalErrors.Broken, journal.BrokenFrom, journal.BreakReason);
    }

    public async Task<CommandJournal?> FindAsync(Guid commandId, CancellationToken cancellationToken)
    {
        if (await context.Commands.AsNoTracking().SingleOrDefaultAsync(c => c.Id == commandId, cancellationToken) is not { } command)
        {
            return null;
        }

        var isBroken = await context.Journals.AnyAsync(
            j => j.DeviceId == command.DeviceId && j.BrokenFrom != null && (j.IsCurrent || j.BrokenAt >= command.CreatedAt), cancellationToken);
        var entries = await context.JournalEntries.AsNoTracking()
            .Where(e => e.CommandId == commandId)
            .Join(context.Journals.Where(j => j.DeviceId == command.DeviceId), e => e.JournalId, j => j.Id, (e, j) => new { Entry = e, j.StartedAt })
            .OrderBy(e => e.StartedAt).ThenBy(e => e.Entry.Sequence)
            .Select(e => e.Entry)
            .ToListAsync(cancellationToken);

        return new CommandJournal(!isBroken, [.. entries.Select(Describe)]);
    }

    private static CommandJournalEntry Describe(JournalEntry entry)
    {
        var result = entry.Type == DispenseResultEntry.TypeName ? DispenseResultEntry.Read(entry.Entry) : null;

        return new CommandJournalEntry(
            entry.Sequence, entry.Type, result?.Dispensed, entry.ReceivedAt, result?.RetractedMinorUnits is null ? null : result.Retracted);
    }

    /// <summary>The device can still report and send its journal. Only a person can let it work again.</summary>
    private async Task SuspendAsync(DeviceId id, CancellationToken cancellationToken)
    {
        var device = await context.Devices.SingleAsync(d => d.Id == id, cancellationToken);
        if (device.State == DeviceState.Active)
        {
            device.Apply(DeviceChange.Suspend);
            context.Add(new DeviceAction(clock.GetUtcNow(), id, DeviceAction.ByServer, DeviceChange.Suspend.Action));
            LogSuspended(id.Value);
        }
    }

    /// <summary>
    /// Whether a device that was registered again begins from the first number with other content. Otherwise it would be a
    /// journal that somebody has replaced. A new key alone proves nothing, because the device can replace it without anybody.
    /// </summary>
    private async Task<bool> IsNewStartAsync(DeviceJournal journal, DeviceKey key, byte[] first, CancellationToken cancellationToken)
    {
        if (journal.KeyId == key.Id
            || journal is { LastSequence: 0, BrokenFrom: null }
            || JournalEntryHeader.Read(first) is not { Sequence: 1 })
        {
            return false;
        }

        if (await FindEntryAsync(journal, 1, cancellationToken) is { } known && known.Entry.AsSpan().SequenceEqual(first))
        {
            return false;
        }

        var end = journal.BrokenAt
            ?? await context.Keys.Where(k => k.Id == journal.KeyId).Select(k => k.EndedAt).SingleAsync(cancellationToken);

        return end is { } since && await context.IsRegisteredSinceAsync(journal.DeviceId, since, cancellationToken);
    }

    /// <summary>
    /// Stops at the first entry that breaks the journal. Returns an error, and nothing is stored, when the journal is fine but
    /// the batch is not: it starts too far, because the server has lost entries that the device still has, or an entry is not
    /// signed with the current key. That proves nothing about the device, and the batch may have been on its way while the
    /// device replaced its key.
    /// </summary>
    private async Task<Error?> AddAsync(
        DeviceJournal journal, DeviceKey key, IReadOnlyList<SignedBytes> entries, CancellationToken cancellationToken)
    {
        var expected = 0L;
        foreach (var (entry, signature) in entries)
        {
            var isFirst = expected == 0;
            var at = isFirst ? journal.LastSequence + 1 : expected;
            var header = JournalEntryHeader.Read(entry);
            var reason = header is null ? JournalBreakReasons.EntryInvalid
                : !isFirst && header.Sequence != expected ? JournalBreakReasons.SequenceGap
                : null;
            if (reason is null && isFirst)
            {
                if (header!.Sequence > at)
                {
                    return JournalErrors.Gap;
                }

                at = header.Sequence;
            }

            reason ??= at > journal.LastSequence
                ? await AddNewAsync(journal, key, header!, entry, signature, cancellationToken)
                : (await FindEntryAsync(journal, at, cancellationToken))!.Entry.AsSpan().SequenceEqual(entry) ? null : JournalBreakReasons.Conflict;
            if (reason is not null)
            {
                journal.Break(at, reason, clock.GetUtcNow());

                return null;
            }

            expected = at + 1;
        }

        return null;
    }

    private async Task<Error?> CheckSignaturesAsync(
        DeviceId device, DeviceKey key, IReadOnlyList<SignedBytes> entries, CancellationToken cancellationToken)
    {
        if (entries.FirstOrDefault(e => !key.Verifies(e.Entry, e.Signature)) is not { } wrong)
        {
            return null;
        }

        if (await IsSignedBeforeAsync(device, wrong.Entry, wrong.Signature, cancellationToken))
        {
            return JournalErrors.KeyReplaced;
        }

        LogNotSigned(device.Value);

        return CommandErrors.SignatureInvalid;
    }

    private async Task<bool> IsSignedBeforeAsync(DeviceId device, byte[] entry, byte[] signature, CancellationToken cancellationToken) =>
        (await context.Keys.AsNoTracking().Where(k => k.DeviceId == device && k.EndedAt != null).ToListAsync(cancellationToken))
        .Exists(key => key.Verifies(entry, signature));

    /// <summary>Returns the reason why the entry breaks the journal, or null.</summary>
    private async Task<string?> AddNewAsync(
        DeviceJournal journal, DeviceKey key, JournalEntryHeader header, byte[] entry, byte[] signature, CancellationToken cancellationToken)
    {
        if (header.PreviousHash != journal.LastHash)
        {
            return JournalBreakReasons.ChainBroken;
        }

        // A device that got the identity of another one goes on with the same journal. The old entries are not its own.
        var isOwn = header.DeviceId == journal.DeviceId.Value;
        DispenseResultEntry? result = null;
        if (isOwn && header.Type == DispenseResultEntry.TypeName && (result = DispenseResultEntry.Read(entry)) is null)
        {
            return JournalBreakReasons.EntryInvalid;
        }

        journal.Add(header.Sequence, entry, key.Id);
        context.Add(new JournalEntry
        {
            JournalId = journal.Id,
            Sequence = header.Sequence,
            Type = header.Type,
            CommandId = isOwn ? header.CommandId : null,
            KeyId = key.Id,
            Entry = entry,
            Signature = signature,
            ReceivedAt = clock.GetUtcNow(),
        });
        if (result is not null && !(await commands.RecordAsync(result, entry, signature, key, cancellationToken)).IsSuccess)
        {
            LogResultNotAccepted(journal.DeviceId.Value, header.Sequence, result.CommandId);
        }

        return null;
    }

    private Task<JournalEntry?> FindEntryAsync(DeviceJournal journal, long sequence, CancellationToken cancellationToken) =>
        context.JournalEntries.AsNoTracking()
            .SingleOrDefaultAsync(e => e.JournalId == journal.Id && e.Sequence == sequence, cancellationToken);

    [LoggerMessage(LogLevel.Error, "The journal of device {DeviceId} cannot be trusted from entry {Sequence}: {Reason}")]
    private partial void LogBroken(Guid deviceId, long sequence, string reason);

    [LoggerMessage(LogLevel.Error, "Device {DeviceId} is suspended until an administrator registers it again")]
    private partial void LogSuspended(Guid deviceId);

    [LoggerMessage(LogLevel.Warning, "A part of the journal of device {DeviceId} was refused, because it is not signed by the device")]
    private partial void LogNotSigned(Guid deviceId);

    [LoggerMessage(LogLevel.Warning, "Entry {Sequence} of device {DeviceId} has a result that does not fit command {CommandId}")]
    private partial void LogResultNotAccepted(Guid deviceId, long sequence, Guid commandId);
}

internal sealed record SignedBytes(byte[] Entry, byte[] Signature);

/// <summary><paramref name="LastSequence"/> is the last entry that the server has. The device goes on with the next one.</summary>
internal sealed record JournalAnswer(long LastSequence, Error? Error, long? BrokenFrom = null, string? Reason = null);

internal static class JournalErrors
{
    public static readonly Error Broken = new("journal_broken", "The journal cannot be trusted from the given entry. Put the device out of service.");
    public static readonly Error Gap = new("journal_gap", "Entries between the last known one and the first sent one are missing. Send them first.");
    public static readonly Error KeyReplaced = new("journal_key_replaced", "An entry is signed with a previous key. Sign it with the current one and send it again.");
    public static readonly Error NoKey = new("invalid_transition", "The device has no key any more.");
    public static readonly Error Invalid = new("journal_request_invalid", "Send at most 100 entries, each with a signature, in base64.");
}
