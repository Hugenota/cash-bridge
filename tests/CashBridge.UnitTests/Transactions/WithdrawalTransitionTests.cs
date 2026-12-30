using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using static CashBridge.Transactions.Contracts.WithdrawalStatus;

namespace CashBridge.UnitTests.Transactions;

/// <summary>The whole state machine as a table. Every pair that is not listed must be refused without any change.</summary>
public sealed class WithdrawalTransitionTests
{
    private const string Hold = "hold-1";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly WithdrawalTimes Times = new();
    private static readonly Money Amount = new(50_000, Currency.PLN);

    private static readonly Dictionary<string, Func<WithdrawalTransaction, Result>> Steps = new()
    {
        ["authorize"] = w => w.Authorize(Hold, Amount, "bank", Now, Times),
        ["authorize late"] = w => w.Authorize(Hold, Amount, "bank", Now.AddSeconds(120), Times),
        ["decline"] = w => w.Decline("bank", Now),
        ["cancel"] = w => w.Cancel("bank", Now),
        ["command withdrawn"] = w => w.ReverseUnclaimed("bank", Now),
        ["command claimed"] = w => w.StartDispensing("device", Now, Times),
        ["dispensed all"] = w => w.ReportDispense(Amount, "device", Now),
        ["dispensed part"] = w => w.ReportDispense(new Money(30_000, Currency.PLN), "device", Now),
        ["dispensed nothing"] = w => w.ReportDispense(new Money(0, Currency.PLN), "device", Now),
        ["dispensed too much"] = w => w.ReportDispense(new Money(50_001, Currency.PLN), "device", Now),
        ["dispensed negative"] = w => w.ReportDispense(new Money(-1, Currency.PLN), "device", Now),
        ["dispensed euro"] = w => w.ReportDispense(new Money(50_000, Currency.EUR), "device", Now),
        ["result contradicted"] = w => Contradict(w),
        ["time passed"] = w => w.PassDeadline(Now, Times),
        ["decided dispensed"] = w => Decide(w, WithdrawalDecisionKind.CashDispensed),
        ["decided nothing"] = w => Decide(w, WithdrawalDecisionKind.NothingDispensed),
        ["settled outside"] = w => Decide(w, WithdrawalDecisionKind.SettledOutside),
        ["notes taken back"] = w => w.ReportDispense(Amount, "device", Now, Amount),
        ["provider confirmed"] = w => w.ConfirmProviderOperation(Now),
        ["provider rejected"] = w => w.RejectProviderOperation("hold_expired", Now),
    };

    /// <summary>The shortest way to every state.</summary>
    private static readonly Dictionary<WithdrawalStatus, string[]> Paths = new()
    {
        [AwaitingAuthorization] = [],
        [Declined] = ["decline"],
        [Cancelled] = ["cancel"],
        [Expired] = ["authorize late"],
        [Authorized] = ["authorize"],
        [Dispensing] = ["authorize", "command claimed"],
        [DispenseUnknown] = ["authorize", "command claimed", "time passed"],
        [Capturing] = ["authorize", "command claimed", "dispensed all"],
        [Reversing] = ["authorize", "command claimed", "dispensed nothing"],
        [Completed] = ["authorize", "command claimed", "dispensed all", "provider confirmed"],
        [Reversed] = ["authorize", "command claimed", "dispensed nothing", "provider confirmed"],
        [ReconciliationRequired] = ["authorize", "command claimed", "dispensed too much"],
        [SettledManually] = ["authorize", "command claimed", "dispensed too much", "settled outside"],
    };

    private static readonly Dictionary<(WithdrawalStatus From, string Step), WithdrawalStatus> Allowed = new()
    {
        [(AwaitingAuthorization, "authorize")] = Authorized,
        [(AwaitingAuthorization, "authorize late")] = Expired,
        [(AwaitingAuthorization, "decline")] = Declined,
        [(AwaitingAuthorization, "cancel")] = Cancelled,
        [(Authorized, "command withdrawn")] = Reversing,
        [(Authorized, "command claimed")] = Dispensing,

        // Events may arrive in any order. A result proves that the device had claimed the command.
        [(Authorized, "dispensed all")] = Capturing,
        [(Authorized, "dispensed part")] = Capturing,
        [(Authorized, "dispensed nothing")] = Reversing,
        [(Authorized, "dispensed too much")] = ReconciliationRequired,
        [(Authorized, "dispensed negative")] = ReconciliationRequired,
        [(Authorized, "dispensed euro")] = ReconciliationRequired,

        [(Dispensing, "dispensed all")] = Capturing,
        [(Dispensing, "dispensed part")] = Capturing,
        [(Dispensing, "dispensed nothing")] = Reversing,
        [(Dispensing, "dispensed too much")] = ReconciliationRequired,
        [(Dispensing, "dispensed negative")] = ReconciliationRequired,
        [(Dispensing, "dispensed euro")] = ReconciliationRequired,
        [(Dispensing, "result contradicted")] = ReconciliationRequired,
        [(Authorized, "result contradicted")] = ReconciliationRequired,
        [(Authorized, "notes taken back")] = ReconciliationRequired,
        [(Dispensing, "notes taken back")] = ReconciliationRequired,
        [(DispenseUnknown, "notes taken back")] = ReconciliationRequired,
        [(ReconciliationRequired, "decided dispensed")] = Capturing,
        [(ReconciliationRequired, "decided nothing")] = Reversing,
        [(ReconciliationRequired, "settled outside")] = SettledManually,
        [(AwaitingAuthorization, "time passed")] = Expired,
        [(Dispensing, "time passed")] = DispenseUnknown,
        [(DispenseUnknown, "time passed")] = ReconciliationRequired,
        [(DispenseUnknown, "dispensed all")] = Capturing,
        [(DispenseUnknown, "dispensed part")] = Capturing,
        [(DispenseUnknown, "dispensed nothing")] = Reversing,
        [(DispenseUnknown, "dispensed too much")] = ReconciliationRequired,
        [(DispenseUnknown, "dispensed negative")] = ReconciliationRequired,
        [(DispenseUnknown, "dispensed euro")] = ReconciliationRequired,
        [(DispenseUnknown, "result contradicted")] = ReconciliationRequired,
        [(Capturing, "provider confirmed")] = Completed,
        [(Capturing, "provider rejected")] = ReconciliationRequired,
        [(Reversing, "provider confirmed")] = Reversed,
        [(Reversing, "provider rejected")] = ReconciliationRequired,
    };

    public static TheoryData<WithdrawalStatus, string> EveryPair => new MatrixTheoryData<WithdrawalStatus, string>(Paths.Keys, Steps.Keys);

    [Fact]
    public void Table_coversEveryStatus() => Paths.Keys.ShouldBe(Enum.GetValues<WithdrawalStatus>(), ignoreOrder: true);

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void EveryStep_inEveryStatus_followsTheTable(WithdrawalStatus from, string step)
    {
        var withdrawal = InStatus(from);
        var transitions = Transitions(withdrawal).Count;

        var result = Steps[step](withdrawal);

        if (Allowed.TryGetValue((from, step), out var to))
        {
            withdrawal.Status.ShouldBe(to);
            var added = Transitions(withdrawal).Skip(transitions).ToList();
            added[0].From.ShouldBe(from);
            added[^1].To.ShouldBe(to);
            result.IsSuccess.ShouldBe(step != "authorize late");
        }
        else
        {
            withdrawal.Status.ShouldBe(from);
            Transitions(withdrawal).Count.ShouldBe(transitions);
            result.IsSuccess.ShouldBeFalse();
            // A provider that is late has to release the hold, no matter who noticed the end of the time first.
            result.Error.Code.ShouldBe(from is Expired && step.StartsWith("authorize", StringComparison.Ordinal)
                ? "session_expired"
                : "invalid_transition");
        }
    }

    internal static WithdrawalTransaction InStatus(WithdrawalStatus status)
    {
        var withdrawal = WithdrawalTransaction.From(new SessionClaimed(
            SessionId.New(), TransactionId.New(), DeviceId.New(), ParticipantId.New(), OperationType.Withdrawal, Amount, Now), Times);
        foreach (var step in Paths[status])
        {
            Steps[step](withdrawal);
        }

        withdrawal.Status.ShouldBe(status);

        return withdrawal;
    }

    /// <summary>It is never refused, because the evidence is always kept. A row outside the table must only leave the status alone.</summary>
    private static Result Contradict(WithdrawalTransaction withdrawal)
    {
        var from = withdrawal.Status;
        var lines = withdrawal.HistoryLength;
        withdrawal.ContradictDispense(new Money(30_000, Currency.PLN), "device", Now);
        withdrawal.HistoryLength.ShouldBe(lines + 1);
        withdrawal.History[^1].Name.ShouldBe("contradictory_result");

        return withdrawal.Status == from ? new Error("invalid_transition", "Only evidence.") : Result.Success;
    }

    /// <summary>Outside the table, settling elsewhere is only noted in the history.</summary>
    private static Result Decide(WithdrawalTransaction withdrawal, WithdrawalDecisionKind kind)
    {
        var from = withdrawal.Status;
        var decision = new WithdrawalDecision(
            Guid.NewGuid(),
            withdrawal.Id,
            withdrawal.HistoryLength,
            kind,
            kind is WithdrawalDecisionKind.CashDispensed ? new Money(30_000, Currency.PLN) : null,
            "staff");
        if (withdrawal.CanDecide(decision) is { IsSuccess: false } refusal)
        {
            return refusal;
        }

        withdrawal.Decide(decision, Now);
        withdrawal.SettledSequence.ShouldBe(withdrawal.HistoryLength);

        return withdrawal.Status == from ? new Error("invalid_transition", "Only a note.") : Result.Success;
    }

    private static List<WithdrawalEvent> Transitions(WithdrawalTransaction withdrawal) =>
        [.. withdrawal.History.Where(entry => entry.From != entry.To)];
}
