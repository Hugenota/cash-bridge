using System.Text.Json.Serialization;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CashBridge.Transactions;

/// <summary>
/// What a device does with its sessions. It is here and not in the Sessions module, because only this module knows
/// whether an earlier withdrawal can still make the device dispense cash.
/// Methods that change something must run inside a database transaction, as an endpoint with an idempotency key does.
/// </summary>
internal sealed class DeviceSessions(
    ISessions sessions,
    ClaimedSessions claimedSessions,
    DispenseOrders orders,
    TransactionsDbContext context,
    IOptions<WithdrawalTimes> times,
    TimeProvider clock)
{
    public static readonly Error DeviceBusy =
        new("device_busy", "The previous withdrawal of this device has not ended. Wait for it or cancel it.");

    private static readonly Error NotFound = new("session_not_found", "This device has no such session.");

    /// <summary>
    /// Opens a session, unless an earlier customer may still receive cash from this device. Otherwise the next person
    /// at the device could take it.
    /// </summary>
    public async Task<Result<OpenedSession>> OpenAsync(
        DeviceId deviceId, OperationType operationType, Money amount, CancellationToken cancellationToken)
    {
        // The new session goes first: it closes the previous code, so no further claim can appear after the check.
        var opened = await sessions.OpenAsync(deviceId, operationType, amount, cancellationToken);
        if (!opened.IsSuccess || !await IsBusyAsync(deviceId, cancellationToken))
        {
            return opened;
        }

        // Nobody has seen its token yet.
        await sessions.CloseAsync(deviceId, opened.Value.SessionId, cancellationToken);

        return DeviceBusy;
    }

    public async Task<Result<DeviceSessionView>> FindAsync(DeviceId deviceId, SessionId sessionId, CancellationToken cancellationToken)
    {
        var session = await sessions.FindAsync(deviceId, sessionId, cancellationToken);
        if (session is null)
        {
            return NotFound;
        }

        if (session.Claim is null)
        {
            return session.IsOpen
                ? new DeviceSessionView(sessionId, DeviceSessionStatus.WaitingForScan, session.ExpiresAt)
                : new DeviceSessionView(sessionId, DeviceSessionStatus.Ended, null);
        }

        // Reads without a lock and without writing. When the process stopped between the claim and the withdrawal, the
        // claim still says how the withdrawal starts, and its event creates it soon.
        var withdrawal = await context.Withdrawals.AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == session.Claim.TransactionId, cancellationToken);

        return View(withdrawal ?? WithdrawalTransaction.From(session.Claim, times.Value));
    }

    /// <summary>
    /// Gives up at the device, until it takes the command over. It succeeds also when the session has already ended without
    /// a withdrawal.
    /// </summary>
    public async Task<Result<DeviceSessionView>> CancelAsync(
        DeviceId deviceId, SessionId sessionId, string actor, CancellationToken cancellationToken)
    {
        await sessions.CloseAsync(deviceId, sessionId, cancellationToken);
        var session = await sessions.FindAsync(deviceId, sessionId, cancellationToken);
        if (session is null)
        {
            return NotFound;
        }

        if (session.Claim is null)
        {
            return new DeviceSessionView(sessionId, DeviceSessionStatus.Ended, null);
        }

        // The session was claimed first, so there is a withdrawal to cancel.
        await claimedSessions.EnsureCreatedAsync(session.Claim, cancellationToken);
        context.ChangeTracker.Clear();
        var withdrawal = (await context.FindForUpdateAsync(session.Claim.TransactionId, cancellationToken))!;
        if (View(withdrawal) is { Status: DeviceSessionStatus.Ended } ended)
        {
            return ended;
        }

        var result = await orders.CancelAsync(withdrawal, actor, clock.GetUtcNow(), cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Error;
        }

        await context.SaveChangesAsync(cancellationToken);

        return View(withdrawal);
    }

    private async Task<bool> IsBusyAsync(DeviceId deviceId, CancellationToken cancellationToken)
    {
        // The process may have stopped between the claim and the withdrawal.
        if (await sessions.FindLastClaimAsync(deviceId, cancellationToken) is { } claim)
        {
            await claimedSessions.EnsureCreatedAsync(claim, cancellationToken);
        }

        var now = clock.GetUtcNow();

        return await context.Withdrawals.AnyAsync(
            w => w.DeviceId == deviceId
                && ((w.Status == WithdrawalStatus.AwaitingAuthorization && w.ExpiresAt > now)
                    || w.Status == WithdrawalStatus.Authorized
                    || w.Status == WithdrawalStatus.Dispensing
                    || w.Status == WithdrawalStatus.DispenseUnknown),
            cancellationToken);
    }

    private DeviceSessionView View(WithdrawalTransaction withdrawal) => withdrawal.StatusAt(clock.GetUtcNow()) switch
    {
        WithdrawalStatus.AwaitingAuthorization =>
            new(withdrawal.SessionId, DeviceSessionStatus.WaitingForConsent, withdrawal.ExpiresAt),
        WithdrawalStatus.Declined or WithdrawalStatus.Cancelled or WithdrawalStatus.Expired
            or WithdrawalStatus.Reversing or WithdrawalStatus.Reversed =>
            new(withdrawal.SessionId, DeviceSessionStatus.Ended, null),
        _ => new(withdrawal.SessionId, DeviceSessionStatus.Authorized, null),
    };
}

/// <summary>What the screen of the device needs. It says nothing about the customer or the provider.</summary>
internal sealed record DeviceSessionView(SessionId SessionId, DeviceSessionStatus Status, DateTimeOffset? ExpiresAt);

/// <summary>The names are part of the Device API.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceSessionStatus>))]
internal enum DeviceSessionStatus
{
    WaitingForScan,
    WaitingForConsent,

    /// <summary>The customer has agreed. From now on the commands for the device say what to do.</summary>
    Authorized,

    /// <summary>No cash will be dispensed.</summary>
    Ended,
}
