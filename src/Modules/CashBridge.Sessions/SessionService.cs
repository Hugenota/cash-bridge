using System.Security.Cryptography;
using System.Text;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CashBridge.Sessions;

internal sealed class SessionService(SessionsDbContext context, TimeProvider clock, IOptions<SessionsOptions> options) : ISessions
{
    /// <summary>10 000.00 in the currency of the operation. It stops obviously wrong amounts, not business limits.</summary>
    private const long MaxMinorUnits = 1_000_000;

    private const int MaxCustomerRefLength = 100;

    private static readonly Error InvalidAmount =
        new("invalid_amount", $"The amount must be between 1 and {MaxMinorUnits} minor units.");

    private static readonly Error InvalidCustomerRef = new(
        "invalid_customer_ref", $"The customer reference must have 1 to {MaxCustomerRefLength} characters and no control characters.");

    private static readonly Error NotFound = new("session_not_found", "No session matches this token.");
    private static readonly Error Expired = new("session_expired", "The QR code is no longer valid. Scan the current one.");
    private static readonly Error AlreadyClaimed = new("session_already_claimed", "The QR code has already been used.");
    private static readonly Error TooManyFailures =
        new("too_many_failed_claims", "Too many unknown tokens were sent. Try again in a minute.");

    public async Task<Result<OpenedSession>> OpenAsync(
        DeviceId deviceId, OperationType operationType, Money amount, CancellationToken cancellationToken)
    {
        if (amount.MinorUnits is < 1 or > MaxMinorUnits)
        {
            return InvalidAmount;
        }

        var now = clock.GetUtcNow();
        var token = QrToken.Create();
        var session = new QrSession
        {
            Id = SessionId.New(),
            TokenHash = QrToken.Hash(token),
            DeviceId = deviceId,
            OperationType = operationType,
            Amount = amount,
            CreatedAt = now,
            ExpiresAt = now + QrSession.Lifetime,
        };

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Database.LockAsync($"sessions:device:{deviceId.Value}", cancellationToken);
        await context.Sessions
            .Where(s => s.DeviceId == deviceId && s.Status == SessionStatus.Open)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionStatus.Closed), cancellationToken);
        context.Add(session);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new OpenedSession(session.Id, options.Value.QrPrefix + token, session.ExpiresAt);
    }

    public async Task<Result<SessionClaimed>> ClaimAsync(
        string token, ParticipantId providerId, string customerRef, string claimKey, CancellationToken cancellationToken)
    {
        if (customerRef.Length is 0 or > MaxCustomerRefLength || customerRef.Any(char.IsControl))
        {
            return InvalidCustomerRef;
        }

        var now = clock.GetUtcNow();
        var minute = FailedClaims.MinuteOf(now);
        if (await context.Set<FailedClaims>().AnyAsync(
            c => c.ProviderId == providerId && c.Minute == minute && c.Count >= FailedClaims.LimitPerMinute, cancellationToken))
        {
            return TooManyFailures;
        }

        var tokenHash = QrToken.Hash(token);
        var claim = new SessionClaim
        {
            TransactionId = TransactionId.New(),
            ProviderId = providerId,
            CustomerRef = customerRef,
            KeyHash = SHA256.HashData(Encoding.UTF8.GetBytes($"claim\n{claimKey}")),
            ClaimedAt = now,
        };

        await using (var transaction = await context.Database.BeginTransactionAsync(cancellationToken))
        {
            // The database decides who is first. Checking the state in memory would let two claims through.
            var claimed = await context.Sessions
                .Where(s => s.TokenHash == tokenHash && s.Status == SessionStatus.Open && s.ExpiresAt > now)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(s => s.Status, SessionStatus.Claimed).SetProperty(s => s.Claim, claim),
                    cancellationToken);
            var session = await context.Sessions.SingleOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);
            if (session is not null)
            {
                if (claimed == 0)
                {
                    return ExplainRefusal(session, claim);
                }

                session.AnnounceClaim();
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                return session.ToClaimed();
            }
        }

        return await CountFailureAsync(providerId, minute, cancellationToken) > FailedClaims.LimitPerMinute ? TooManyFailures : NotFound;
    }

    public async Task<SessionState?> FindAsync(DeviceId deviceId, SessionId sessionId, CancellationToken cancellationToken)
    {
        var session = await context.Sessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.DeviceId == deviceId, cancellationToken);

        return session is null
            ? null
            : new SessionState(
                session.Id,
                session.Status is SessionStatus.Open && session.ExpiresAt > clock.GetUtcNow(),
                session.ExpiresAt,
                session.Claim is null ? null : session.ToClaimed());
    }

    public async Task<SessionClaimed?> FindLastClaimAsync(DeviceId deviceId, CancellationToken cancellationToken)
    {
        var session = await context.Sessions.AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Status == SessionStatus.Claimed)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return session?.ToClaimed();
    }

    public Task CloseAsync(DeviceId deviceId, SessionId sessionId, CancellationToken cancellationToken) =>
        context.Sessions
            .Where(s => s.Id == sessionId && s.DeviceId == deviceId && s.Status == SessionStatus.Open)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionStatus.Closed), cancellationToken);

    private static Result<SessionClaimed> ExplainRefusal(QrSession session, SessionClaim attempt)
    {
        if (session.Claim is not { } winner)
        {
            return Expired;
        }

        var isRepeated = winner.ProviderId == attempt.ProviderId
            && winner.CustomerRef == attempt.CustomerRef
            && winner.KeyHash.AsSpan().SequenceEqual(attempt.KeyHash);

        return isRepeated ? session.ToClaimed() : AlreadyClaimed;
    }

    /// <summary>Counts in one statement, so parallel attempts cannot exceed the limit.</summary>
    private async Task<int> CountFailureAsync(ParticipantId providerId, DateTimeOffset minute, CancellationToken cancellationToken)
    {
        var counts = await context.Database.SqlQuery<int>(
            $"""
            INSERT INTO sessions.failed_claims AS current (provider_id, minute, count) VALUES ({providerId.Value}, {minute}, 1)
            ON CONFLICT (provider_id) DO UPDATE SET
                count = CASE WHEN current.minute = excluded.minute THEN current.count + 1 ELSE 1 END,
                minute = excluded.minute
            RETURNING count AS "Value"
            """).ToListAsync(cancellationToken);

        return counts[0];
    }
}
