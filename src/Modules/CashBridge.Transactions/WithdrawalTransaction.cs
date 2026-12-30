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

    /// <summary>The name of the line in the history about a refusal of the provider.</summary>
    public const string Rejected = "provider_rejected";

    /// <summary>The name of the line in the history about the command that the device has taken over.</summary>
    public const string Claimed = "dispensing_started";

    public static readonly Error EvidenceChanged =
        new("evidence_changed", "Something has happened since the decision was proposed. Look at the evidence again.");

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

    /// <summary>The first result reported by the device, or what a person has decided. Null as long as nobody knows it.</summary>
    public Money? DispensedAmount { get; private set; }

    /// <summary>The part of the reported result that the device took back, or null when there was none.</summary>
    public Money? RetractedAmount { get; private set; }

    /// <summary>Whether the binding result of the device has reached this module, no matter what it has changed.</summary>
    public bool IsResultKnown { get; private set; }

    /// <summary>Every dispute up to this line of the history is settled.</summary>
    public int SettledSequence { get; private set; }

    /// <summary>The last decision of a person that was carried out.</summary>
    public Guid? DecisionId { get; private set; }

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
        var result = MoveFrom(WithdrawalStatus.Authorized, WithdrawalStatus.Dispensing, Claimed, actor, now);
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
                RequireReconciliation(Contracts.ReconciliationReason.ReportMissing, "report_not_found", System, now);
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
    public Result ReportDispense(
        Money dispensed, string actor, DateTimeOffset now, Money? retracted = null, long? journalSequence = null)
    {
        IsResultKnown = true;
        if (Status is WithdrawalStatus.Authorized)
        {
            // The result may overtake the message that the command was claimed.
            Move(WithdrawalStatus.Dispensing, Claimed, actor, now);
        }

        // A late first report is as good as one in time. It is the answer that a person would look for.
        var isAwaited = Status is WithdrawalStatus.Dispensing or WithdrawalStatus.DispenseUnknown
            || ReconciliationReason is Contracts.ReconciliationReason.ReportMissing;
        if (!isAwaited)
        {
            if (DispensedAmount != dispensed || RetractedAmount != retracted)
            {
                var (name, reason) = DecisionId is null
                    ? ("contradictory_result", Contracts.ReconciliationReason.ContradictoryResult)
                    : ("late_result", Contracts.ReconciliationReason.LateResult);
                AddToHistory(Status, name, actor, now, dispensed, retracted: retracted, journalSequence: journalSequence);
                Dispute(reason, now);
            }

            return InvalidTransition();
        }

        var wasDisputed = Status is WithdrawalStatus.ReconciliationRequired;
        (DispensedAmount, RetractedAmount) = (dispensed, retracted);
        var isPossible = dispensed.Currency == Amount.Currency && dispensed.MinorUnits >= 0 && dispensed <= Amount;
        if (!isPossible)
        {
            RequireReconciliation(Contracts.ReconciliationReason.ImpossibleResult, "impossible_result", actor, now, dispensed, retracted, journalSequence);

            return Result.Success;
        }

        if (retracted is not null)
        {
            RequireReconciliation(Contracts.ReconciliationReason.CashRetracted, "cash_retracted", actor, now, dispensed, retracted, journalSequence);

            return Result.Success;
        }

        Move(dispensed.MinorUnits > 0 ? WithdrawalStatus.Capturing : WithdrawalStatus.Reversing, "dispensed", actor, now, dispensed, journalSequence: journalSequence);
        ScheduleProviderOperation(now);
        if (wasDisputed)
        {
            Settle(null, journalSequence, now);
        }

        return Result.Success;
    }

    /// <summary>
    /// A signed result that cannot be true together with the binding one, or a result of a command that the device never
    /// took over. While the binding result is not known, nobody can tell what is true, so the funds stay on hold and a person
    /// decides. In any other status it is only evidence. In <see cref="WithdrawalStatus.Authorized"/> the command has to be
    /// taken back first, see <see cref="DispenseOrders.TakeBackAsync"/>.
    /// </summary>
    public void ContradictDispense(Money dispensed, string actor, DateTimeOffset now, long? journalSequence = null)
    {
        const string Name = "contradictory_result";
        if (Status is WithdrawalStatus.Authorized or WithdrawalStatus.Dispensing or WithdrawalStatus.DispenseUnknown
            || ReconciliationReason is Contracts.ReconciliationReason.ReportMissing)
        {
            RequireReconciliation(Contracts.ReconciliationReason.ContradictoryResult, Name, actor, now, dispensed, journalSequence: journalSequence);
        }
        else
        {
            AddToHistory(Status, Name, actor, now, dispensed, journalSequence: journalSequence);
            Dispute(Contracts.ReconciliationReason.ContradictoryResult, now);
        }
    }

    /// <summary>
    /// Whether a person may decide this now. After the end, or while the funds are moving, the only thing left is to note
    /// that the matter has been settled outside the platform.
    /// </summary>
    public Result CanDecide(WithdrawalDecision decision)
    {
        if (DecisionId == decision.Id)
        {
            return Result.Success;
        }

        if (HistoryLength != decision.Version)
        {
            return EvidenceChanged;
        }

        var isAllowed = decision.Kind switch
        {
            WithdrawalDecisionKind.SettledOutside => true,
            WithdrawalDecisionKind.NothingDispensed => Status is WithdrawalStatus.ReconciliationRequired,
            _ => Status is WithdrawalStatus.ReconciliationRequired
                && decision.Dispensed is { MinorUnits: > 0 } dispensed && dispensed.Currency == Amount.Currency && dispensed <= Amount,
        };

        return isAllowed ? Result.Success : InvalidTransition();
    }

    /// <summary>Carries out a decision that <see cref="CanDecide"/> has allowed. Repeating the same one changes nothing.</summary>
    public void Decide(WithdrawalDecision decision, DateTimeOffset now)
    {
        if (DecisionId == decision.Id)
        {
            return;
        }

        switch (decision.Kind)
        {
            case WithdrawalDecisionKind.CashDispensed:
                DispensedAmount = decision.Dispensed;
                Move(WithdrawalStatus.Capturing, "decided_dispensed", decision.Actor, now, DispensedAmount);
                ScheduleProviderOperation(now);
                break;
            case WithdrawalDecisionKind.NothingDispensed:
                DispensedAmount = new Money(0, Amount.Currency);
                Move(WithdrawalStatus.Reversing, "decided_not_dispensed", decision.Actor, now, DispensedAmount);
                ScheduleProviderOperation(now);
                break;
            default:
                const string Name = "settled_outside";
                if (Status is WithdrawalStatus.ReconciliationRequired)
                {
                    Move(WithdrawalStatus.SettledManually, Name, decision.Actor, now);
                }
                else
                {
                    AddToHistory(Status, Name, decision.Actor, now);
                }

                break;
        }

        DecisionId = decision.Id;
        Settle(decision.Id, null, now);
    }

    /// <summary>The provider has confirmed the operation with <see cref="ProviderOperationId"/>.</summary>
    public Result ConfirmProviderOperation(DateTimeOffset now) => FinishProviderOperation(
        Status is WithdrawalStatus.Capturing ? WithdrawalStatus.Completed : WithdrawalStatus.Reversed, "provider_confirmed", null, now);

    /// <summary>A clear refusal. The cash and the funds do not match, so a person has to look at it.</summary>
    public Result RejectProviderOperation(string reason, DateTimeOffset now)
    {
        var cause = Status is WithdrawalStatus.Capturing
            ? Contracts.ReconciliationReason.CaptureRejected
            : Contracts.ReconciliationReason.ReleaseRejected;
        var result = FinishProviderOperation(WithdrawalStatus.ReconciliationRequired, Rejected, reason, now);
        if (result.IsSuccess)
        {
            ReconciliationReason = cause;
            Dispute(cause, now);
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
        // A decision after a refusal starts a new operation with its own attempts.
        ProviderOperationId = Guid.CreateVersion7();
        ProviderAttempts = 0;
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
        WithdrawalStatus to,
        string name,
        string actor,
        DateTimeOffset now,
        Money? amount = null,
        string? reason = null,
        Money? retracted = null,
        long? journalSequence = null)
    {
        AddToHistory(to, name, actor, now, amount, reason, retracted, journalSequence);
        (Status, DeadlineAt, ReconciliationReason) = (to, null, null);
    }

    private void RequireReconciliation(
        ReconciliationReason reason,
        string name,
        string actor,
        DateTimeOffset now,
        Money? amount = null,
        Money? retracted = null,
        long? journalSequence = null)
    {
        Move(WithdrawalStatus.ReconciliationRequired, name, actor, now, amount, null, retracted, journalSequence);
        ReconciliationReason = reason;
        Dispute(reason, now);
    }

    private void Settle(Guid? decision, long? journalSequence, DateTimeOffset now)
    {
        SettledSequence = HistoryLength;
        Raise(new DisputeSettled(Id, HistoryLength, decision, journalSequence, now));
    }

    /// <summary>The last line of the history needs a person.</summary>
    private void Dispute(ReconciliationReason reason, DateTimeOffset now) =>
        Raise(new WithdrawalDisputed(Id, HistoryLength, reason, now));

    private void AddToHistory(
        WithdrawalStatus to,
        string name,
        string actor,
        DateTimeOffset now,
        Money? amount = null,
        string? reason = null,
        Money? retracted = null,
        long? journalSequence = null) =>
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
            Retracted = retracted,
            JournalSequence = journalSequence,
        });

    private Error InvalidTransition() => new("invalid_transition", $"This is not possible in the status {Status}.");
}
