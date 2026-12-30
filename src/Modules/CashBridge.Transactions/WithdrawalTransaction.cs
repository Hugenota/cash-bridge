using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Transactions;

/// <summary>A withdrawal from the moment when a provider claimed the session of a device.</summary>
internal sealed class WithdrawalTransaction : AggregateRoot
{
    /// <summary>How long the customer may take to confirm the operation in the application of the provider.</summary>
    public static readonly TimeSpan AuthorizationTime = TimeSpan.FromSeconds(120);

    private WithdrawalTransaction()
    {
    }

    public TransactionId Id { get; private init; }

    public SessionId SessionId { get; private init; }

    public DeviceId DeviceId { get; private init; }

    public ParticipantId ProviderId { get; private init; }

    public Money Amount { get; private init; }

    public WithdrawalStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    /// <summary>After this time an authorization is refused.</summary>
    public DateTimeOffset ExpiresAt { get; private init; }

    /// <summary>Uses only the claim, so it gives the same transaction no matter who calls it and when.</summary>
    public static WithdrawalTransaction From(SessionClaimed claim) => new()
    {
        Id = claim.TransactionId,
        SessionId = claim.SessionId,
        DeviceId = claim.DeviceId,
        ProviderId = claim.ProviderId,
        Amount = claim.Amount,
        CreatedAt = claim.ClaimedAt,
        ExpiresAt = claim.ClaimedAt + AuthorizationTime,
    };
}

/// <summary>The names are part of the Partner API.</summary>
internal enum WithdrawalStatus
{
    AwaitingAuthorization,
}
