using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Sessions;

/// <summary>
/// One QR code on the screen of a device. An open session is valid only until <see cref="ExpiresAt"/>, so nothing has
/// to run at that moment.
/// </summary>
internal sealed class QrSession : AggregateRoot
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(120);

    public required SessionId Id { get; init; }

    public required byte[] TokenHash { get; init; }

    public required DeviceId DeviceId { get; init; }

    public required OperationType OperationType { get; init; }

    public required Money Amount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public SessionStatus Status { get; private set; }

    public SessionClaim? Claim { get; private set; }

    public void AnnounceClaim() => Raise(ToClaimed());

    public SessionClaimed ToClaimed() => Claim is null
        ? throw new InvalidOperationException("The session has not been claimed.")
        : new(Id, Claim.TransactionId, DeviceId, Claim.ProviderId, OperationType, Amount, Claim.ClaimedAt);
}

internal enum SessionStatus
{
    /// <summary>Can be claimed until it expires.</summary>
    Open,

    /// <summary>Belongs to one provider and one transaction.</summary>
    Claimed,

    /// <summary>Replaced by a newer session of the same device.</summary>
    Closed,
}

internal sealed class SessionClaim
{
    public required TransactionId TransactionId { get; init; }

    public required ParticipantId ProviderId { get; init; }

    public required string CustomerRef { get; init; }

    /// <summary>Hash of the idempotency key. It recognizes a repeated claim.</summary>
    public required byte[] KeyHash { get; init; }

    public required DateTimeOffset ClaimedAt { get; init; }
}
