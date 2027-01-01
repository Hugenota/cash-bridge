using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Transactions;

/// <summary>
/// A withdrawal and all rules about its state. A method either makes the whole step or returns a refusal.
/// The caller loads it with a row lock and saves it, so two steps never happen at the same time.
/// </summary>
internal sealed class WithdrawalTransaction : AggregateRoot
{
    /// <summary>The actor of a step that nobody asked for.</summary>
    public const string System = "system";

    private const int MaxHoldReferenceLength = 100;

    /// <summary>One call takes at most 30 seconds.</summary>
    private static readonly TimeSpan ProviderCallLimit = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);

    private static readonly Error AmountMismatch =
        new("amount_mismatch", "The amount or the currency differs from the session.");

    private static readonly Error InvalidHoldReference = new(
        "invalid_hold_reference", $"The hold reference must have 1 to {MaxHoldReferenceLength} characters and no control characters.");

    private static readonly Error SessionExpired =
        new("session_expired", "The time for the authorization has passed. Release the hold.");

    private readonly List<WithdrawalEvent> _history = [];

    private WithdrawalTransaction()
    {
    }

    public TransactionId Id { get; private init; }

    public SessionId SessionId { get; private init; }

    public DeviceId DeviceId { get; private init; }

    public ParticipantId ProviderId { get; private init; }

    /// <summary>The amount that the device asked for. An authorization must repeat it.</summary>
    public Money Amount { get; private init; }

    public WithdrawalStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    /// <summary>From this moment on an authorization is refused.</summary>
    public DateTimeOffset ExpiresAt { get; private init; }

    /// <summary>What the provider calls the held funds.</summary>
    public string? HoldReference { get; private set; }

    /// <summary>The command for the device. It exists since the authorization, so sending it again is harmless.</summary>
    public Guid? CommandId { get; private set; }

    /// <summary>Set together with <see cref="CommandId"/>.</summary>
    public DateTimeOffset? ClaimDeadline { get; private set; }

    /// <summary>When the current status has lasted too long. Null when it may last forever.</summary>
    public DateTimeOffset? DeadlineAt { get; private set; }

    /// <summary>Set exactly in <see cref="WithdrawalStatus.ReconciliationRequired"/>.</summary>
    public ReconciliationReason? ReconciliationReason { get; private set; }

    /// <summary>The first result reported by the device.</summary>
    public Money? DispensedAmount { get; private set; }

    /// <summary>
    /// The capture or the release. It is saved together with the state that needs it, so it exists before the first
    /// call and every repeated call uses the same one.
    /// </summary>
    public Guid? ProviderOperationId { get; private set; }

    /// <summary>When the provider should be called. Null when there is nothing to do.</summary>
    public DateTimeOffset? NextProviderAttemptAt { get; private set; }

    public int ProviderAttempts { get; private set; }

    /// <summary>Counted here, because the history is not loaded with the withdrawal.</summary>
    public int HistoryLength { get; private set; }

    /// <summary>The lines added since the withdrawal was loaded.</summary>
    public IReadOnlyList<WithdrawalEvent> History => _history;

    /// <summary>Uses only the claim, so it gives the same transaction no matter who calls it and when.</summary>
    public static WithdrawalTransaction From(SessionClaimed claim, WithdrawalTimes times) => new()
    {
        Id = claim.TransactionId,
        SessionId = claim.SessionId,
        DeviceId = claim.DeviceId,
        ProviderId = claim.ProviderId,
        Amount = claim.Amount,
        CreatedAt = claim.ClaimedAt,
        ExpiresAt = claim.ClaimedAt + times.Authorization,
        DeadlineAt = claim.ClaimedAt + times.Authorization,
    };

    /// <summary>What a partner sees. Nobody can authorize after the deadline, even though nothing has been saved then.</summary>
    public WithdrawalStatus StatusAt(DateTimeOffset now) => StatusAt(Status, ExpiresAt, now);

    /// <summary>The same rule for a query that does not load the whole withdrawal.</summary>
    public static WithdrawalStatus StatusAt(WithdrawalStatus status, DateTimeOffset expiresAt, DateTimeOffset now) =>
        status is WithdrawalStatus.AwaitingAuthorization && expiresAt <= now ? WithdrawalStatus.Expired : status;

    /// <summary>
    /// The provider holds the funds. A late authorization also saves the expiration, although it returns a refusal.
    /// </summary>
    public Result Authorize(string holdReference, Money amount, string actor, DateTimeOffset now, WithdrawalTimes times)
    {
        if (Status is WithdrawalStatus.Expired)
        {
            // The same answer, no matter who noticed the end of the time first.
            return SessionExpired;
        }

        if (Status is not WithdrawalStatus.AwaitingAuthorization)
        {
            return InvalidTransition();
        }

        if (holdReference.Length is 0 or > MaxHoldReferenceLength || holdReference.Any(char.IsControl))
        {
            return InvalidHoldReference;
        }

        if (amount != Amount)
        {
            return AmountMismatch;
        }

        if (ExpiresAt <= now)
        {
            Move(WithdrawalStatus.Expired, "expired", System, now);

            return SessionExpired;
        }

        HoldReference = holdReference;
        CommandId = Guid.CreateVersion7();
        ClaimDeadline = now + times.Claim;
        Move(WithdrawalStatus.Authorized, "authorized", actor, now);
        DeadlineAt = ClaimDeadline;
        Raise(new WithdrawalAuthorized(Id, CommandId.Value, DeviceId, Amount, ClaimDeadline.Value));

        return Result.Success;
    }

    public Result Decline(string actor, DateTimeOffset now) =>
        MoveFrom(WithdrawalStatus.AwaitingAuthorization, WithdrawalStatus.Declined, "declined", actor, now);

    /// <summary>Cancels before the authorization. Later only <see cref="ReverseUnclaimed"/> is safe.</summary>
    public Result Cancel(string actor, DateTimeOffset now) =>
        MoveFrom(WithdrawalStatus.AwaitingAuthorization, WithdrawalStatus.Cancelled, "cancelled", actor, now);

    /// <summary>
    /// Call it only after the Devices module has confirmed that the command was withdrawn and can never be claimed.
    /// Otherwise the hold could be released while the device dispenses cash.
    /// </summary>
    public Result ReverseUnclaimed(string actor, DateTimeOffset now)
    {
        var result = MoveFrom(WithdrawalStatus.Authorized, WithdrawalStatus.Reversing, "command_withdrawn", actor, now);
        if (result.IsSuccess)
        {
            ScheduleProviderOperation(now);
        }

        return result;
    }

    public Result StartDispensing(string actor, DateTimeOffset now, WithdrawalTimes times)
    {
        var result = MoveFrom(WithdrawalStatus.Authorized, WithdrawalStatus.Dispensing, "dispensing_started", actor, now);
        if (result.IsSuccess)
        {
            DeadlineAt = now + times.Report;
        }

        return result;
    }

    /// <summary>
    /// The current status has lasted too long. The deadline of an authorized withdrawal is not here, because time alone
    /// cannot tell whether the device has taken the command over. Silence of the device never moves the funds.
    /// </summary>
    public Result PassDeadline(DateTimeOffset now, WithdrawalTimes times)
    {
        switch (Status)
        {
            case WithdrawalStatus.AwaitingAuthorization:
                Move(WithdrawalStatus.Expired, "expired", System, now);
                break;
            case WithdrawalStatus.Dispensing:
                Move(WithdrawalStatus.DispenseUnknown, "report_missing", System, now);
                DeadlineAt = now + times.MissingReport;
                break;
            case WithdrawalStatus.DispenseUnknown:
                RequireReconciliation(Transactions.ReconciliationReason.ReportMissing, "report_not_found", System, now);
                break;
            default:
                return InvalidTransition();
        }

        return Result.Success;
    }

    /// <summary>
    /// The physical result. Only the first one counts. A different later one is kept as evidence and changes nothing,
    /// because the funds may already be moving.
    /// </summary>
    public Result ReportDispense(Money dispensed, string actor, DateTimeOffset now)
    {
        if (Status is WithdrawalStatus.Authorized)
        {
            // The result may overtake the message that the command was claimed.
            Move(WithdrawalStatus.Dispensing, "dispensing_started", actor, now);
        }

        // A late first report is as good as one in time. It is the answer that a person would look for.
        var isAwaited = Status is WithdrawalStatus.Dispensing or WithdrawalStatus.DispenseUnknown
            || ReconciliationReason is Transactions.ReconciliationReason.ReportMissing;
        if (!isAwaited)
        {
            if (DispensedAmount != dispensed)
            {
                AddToHistory(Status, "contradictory_result", actor, now, dispensed);
            }

            return InvalidTransition();
        }

        DispensedAmount = dispensed;
        var isPossible = dispensed.Currency == Amount.Currency && dispensed.MinorUnits >= 0 && dispensed <= Amount;
        if (!isPossible)
        {
            RequireReconciliation(Transactions.ReconciliationReason.ImpossibleResult, "impossible_result", actor, now, dispensed);

            return Result.Success;
        }

        Move(dispensed.MinorUnits > 0 ? WithdrawalStatus.Capturing : WithdrawalStatus.Reversing, "dispensed", actor, now, dispensed);
        ScheduleProviderOperation(now);

        return Result.Success;
    }

    /// <summary>
    /// A signed result that cannot be true together with the binding one, or a result of a command that the device never
    /// took over. While the result is not known, nobody can tell which result is true, so a person decides. In any other status it is
    /// only evidence.
    /// </summary>
    public void ContradictDispense(Money dispensed, string actor, DateTimeOffset now)
    {
        const string Name = "contradictory_result";
        if (Status is WithdrawalStatus.Dispensing or WithdrawalStatus.DispenseUnknown
            || ReconciliationReason is Transactions.ReconciliationReason.ReportMissing)
        {
            RequireReconciliation(Transactions.ReconciliationReason.ContradictoryResult, Name, actor, now, dispensed);
        }
        else
        {
            AddToHistory(Status, Name, actor, now, dispensed);
        }
    }

    /// <summary>The provider has confirmed the operation with <see cref="ProviderOperationId"/>.</summary>
    public Result ConfirmProviderOperation(DateTimeOffset now) => FinishProviderOperation(
        Status is WithdrawalStatus.Capturing ? WithdrawalStatus.Completed : WithdrawalStatus.Reversed, "provider_confirmed", null, now);

    /// <summary>A clear refusal. The cash and the funds do not match, so a person has to look at it.</summary>
    public Result RejectProviderOperation(string reason, DateTimeOffset now)
    {
        var result = FinishProviderOperation(WithdrawalStatus.ReconciliationRequired, "provider_rejected", reason, now);
        if (result.IsSuccess)
        {
            ReconciliationReason = Transactions.ReconciliationReason.ProviderRejected;
        }

        return result;
    }

    /// <summary>
    /// Keeps other workers away while one of them calls the provider. If that worker stops, the call is repeated later.
    /// </summary>
    public void ReserveProviderAttempt(DateTimeOffset now) => NextProviderAttemptAt = now + ProviderCallLimit;

    /// <summary>The outcome is unknown. That is not a refusal, so the same operation is repeated without a last attempt.</summary>
    public void RetryProviderOperation(DateTimeOffset now)
    {
        ProviderAttempts++;
        var delay = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(ProviderAttempts, 20)));
        NextProviderAttemptAt = now + (delay < MaxRetryDelay ? delay : MaxRetryDelay);
    }

    private Result FinishProviderOperation(WithdrawalStatus to, string name, string? reason, DateTimeOffset now)
    {
        if (Status is not (WithdrawalStatus.Capturing or WithdrawalStatus.Reversing))
        {
            return InvalidTransition();
        }

        NextProviderAttemptAt = null;
        Move(to, name, System, now, reason: reason);

        return Result.Success;
    }

    private void ScheduleProviderOperation(DateTimeOffset now)
    {
        ProviderOperationId = Guid.CreateVersion7();
        NextProviderAttemptAt = now;
    }

    private Result MoveFrom(WithdrawalStatus from, WithdrawalStatus to, string name, string actor, DateTimeOffset now)
    {
        if (Status != from)
        {
            return InvalidTransition();
        }

        Move(to, name, actor, now);

        return Result.Success;
    }

    private void Move(
        WithdrawalStatus to, string name, string actor, DateTimeOffset now, Money? amount = null, string? reason = null)
    {
        AddToHistory(to, name, actor, now, amount, reason);
        (Status, DeadlineAt, ReconciliationReason) = (to, null, null);
    }

    private void RequireReconciliation(
        ReconciliationReason reason, string name, string actor, DateTimeOffset now, Money? amount = null)
    {
        Move(WithdrawalStatus.ReconciliationRequired, name, actor, now, amount);
        ReconciliationReason = reason;
    }

    private void AddToHistory(
        WithdrawalStatus to, string name, string actor, DateTimeOffset now, Money? amount = null, string? reason = null) =>
        _history.Add(new WithdrawalEvent
        {
            WithdrawalId = Id,
            Sequence = ++HistoryLength,
            Name = name,
            From = Status,
            To = to,
            Actor = actor,
            OccurredAt = now,
            Amount = amount,
            Reason = reason,
        });

    private Error InvalidTransition() => new("invalid_transition", $"This is not possible in the status {Status}.");
}
