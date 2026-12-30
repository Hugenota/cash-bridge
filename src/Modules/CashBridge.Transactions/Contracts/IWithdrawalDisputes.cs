using System.Text.Json.Serialization;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;

namespace CashBridge.Transactions.Contracts;

/// <summary>For the module that lets people settle what the evidence cannot.</summary>
public interface IWithdrawalDisputes
{
    /// <summary>Returns the current state from the database, or null when there is no such withdrawal.</summary>
    Task<DisputedWithdrawal?> FindAsync(TransactionId id, CancellationToken cancellationToken);

    /// <summary>
    /// Carries a decision out, once for every <see cref="WithdrawalDecision.Id"/>. It is refused with
    /// <c>evidence_changed</c> when anything has happened since the person saw the withdrawal.
    /// </summary>
    Task<Result> DecideAsync(WithdrawalDecision decision, CancellationToken cancellationToken);
}

/// <summary>
/// <paramref name="Version"/> changes with every line of the history. Every dispute up to the line
/// <paramref name="SettledSequence"/> is settled. <paramref name="IsClaimed"/> tells whether the device took the command
/// over, so cash may have come out. <paramref name="Dispensed"/> is null as long as nobody
/// knows it, and so is <paramref name="Captured"/>. <paramref name="Held"/> is what the provider held when it was last
/// known: a provider does not tell when a hold ends by itself. <paramref name="Refusal"/> is the code of its last refusal.
/// </summary>
public sealed record DisputedWithdrawal(
    TransactionId Id,
    WithdrawalStatus Status,
    int Version,
    int SettledSequence,
    Money Amount,
    DeviceId DeviceId,
    ParticipantId ProviderId,
    Guid? CommandId,
    bool IsClaimed,
    string? HoldReference,
    Money? Dispensed,
    Money? Retracted,
    Money? Captured,
    Money? Held,
    string? Refusal);

/// <summary>
/// The caller gives <paramref name="Id"/> and saves it before the first call. <paramref name="Version"/> is the one that both
/// people have seen. <paramref name="Dispensed"/> is only for <see cref="WithdrawalDecisionKind.CashDispensed"/>, and
/// <paramref name="Actor"/>, who approved it, goes to the history.
/// </summary>
public sealed record WithdrawalDecision(
    Guid Id, TransactionId TransactionId, int Version, WithdrawalDecisionKind Kind, Money? Dispensed, string Actor);

[JsonConverter(typeof(StrictEnumConverter<WithdrawalDecisionKind>))]
public enum WithdrawalDecisionKind
{
    /// <summary>The provider captures the given amount and releases the rest.</summary>
    CashDispensed,

    /// <summary>The provider releases the whole hold.</summary>
    NothingDispensed,

    /// <summary>
    /// The people involved have settled it themselves, so the platform moves nothing. The only decision about a withdrawal
    /// that does not wait for one.
    /// </summary>
    SettledOutside,
}
