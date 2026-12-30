using CashBridge.SharedKernel;

namespace CashBridge.Sessions.Contracts;

/// <summary>Short, single-use links between a device and a customer of a provider.</summary>
public interface ISessions
{
    /// <summary>
    /// Opens a session for the QR code on the screen of a device. The previous open session of that device is closed,
    /// so only the code that is visible now can be claimed.
    /// </summary>
    /// <returns>A refusal with the code <c>invalid_amount</c>, or the new session.</returns>
    Task<Result<OpenedSession>> OpenAsync(
        DeviceId deviceId, OperationType operationType, Money amount, CancellationToken cancellationToken);

    /// <summary>
    /// Claims a session with the token from its QR code. Of many attempts, exactly one succeeds. Repeating the same
    /// claim with the same <paramref name="claimKey"/> returns the first result, so a caller that crashed can finish.
    /// A claim is not a consent of the customer and moves no money.
    /// </summary>
    /// <param name="token">The token from the QR code. It is a secret and must not be logged.</param>
    /// <param name="providerId">The authenticated provider.</param>
    /// <param name="customerRef">What the provider calls the customer. It stays in this module.</param>
    /// <param name="claimKey">The idempotency key of the request.</param>
    /// <param name="cancellationToken">Cancels waiting for the database.</param>
    /// <returns>
    /// The claim, or a refusal with the code <c>invalid_customer_ref</c>, <c>session_not_found</c>,
    /// <c>session_expired</c>, <c>session_already_claimed</c>, or <c>too_many_failed_claims</c>.
    /// </returns>
    Task<Result<SessionClaimed>> ClaimAsync(
        string token, ParticipantId providerId, string customerRef, string claimKey, CancellationToken cancellationToken);

    /// <summary>Returns a session of this device, or null. A session of another device looks like a missing one.</summary>
    Task<SessionState?> FindAsync(DeviceId deviceId, SessionId sessionId, CancellationToken cancellationToken);

    /// <summary>Returns the newest claim at this device, or null when nobody has claimed anything there yet.</summary>
    Task<SessionClaimed?> FindLastClaimAsync(DeviceId deviceId, CancellationToken cancellationToken);

    /// <summary>Disables the QR code, unless it has already been claimed.</summary>
    Task CloseAsync(DeviceId deviceId, SessionId sessionId, CancellationToken cancellationToken);
}
