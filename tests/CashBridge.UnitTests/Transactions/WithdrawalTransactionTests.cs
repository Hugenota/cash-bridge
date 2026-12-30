using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using static CashBridge.Transactions.Contracts.WithdrawalStatus;

namespace CashBridge.UnitTests.Transactions;

public sealed class WithdrawalTransactionTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly WithdrawalTimes Times = new();
    private static readonly Money Amount = new(50_000, Currency.PLN);

    [Theory]
    [InlineData(49_999, "PLN")]
    [InlineData(50_001, "PLN")]
    [InlineData(50_000, "EUR")]
    public void Authorize_withOtherAmount_isRefusedWithoutChange(long minorUnits, string currency)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(AwaitingAuthorization);

        var result = withdrawal.Authorize("hold-1", new Money(minorUnits, Currency.FromCode(currency).Value), "bank", Now, Times);

        result.Error.Code.ShouldBe("amount_mismatch");
        withdrawal.Status.ShouldBe(AwaitingAuthorization);
        withdrawal.HoldReference.ShouldBeNull();
        withdrawal.TakeEvents().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\nb")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901")]
    public void Authorize_withUnusableHoldReference_isRefusedWithoutChange(string hold)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(AwaitingAuthorization);

        withdrawal.Authorize(hold, Amount, "bank", Now, Times).Error.Code.ShouldBe("invalid_hold_reference");
        withdrawal.Status.ShouldBe(AwaitingAuthorization);
    }

    [Theory]
    [InlineData(119, Authorized, null)]
    [InlineData(120, Expired, "session_expired")]
    public void Authorize_aroundTheDeadline_worksOnlyBeforeIt(int seconds, WithdrawalStatus expected, string? refusal)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(AwaitingAuthorization);

        var result = withdrawal.Authorize("hold-1", Amount, "bank", Now.AddSeconds(seconds), Times);

        withdrawal.Status.ShouldBe(expected);
        (result.IsSuccess ? null : result.Error.Code).ShouldBe(refusal);
    }

    [Fact]
    public void Authorized_withdrawal_announcesOneCommandForTheDevice()
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(Authorized);
        withdrawal.Authorize("hold-2", Amount, "bank", Now, Times);

        var announced = withdrawal.TakeEvents().ShouldHaveSingleItem().ShouldBeOfType<WithdrawalAuthorized>();

        announced.CommandId.ShouldBe(withdrawal.CommandId!.Value);
        announced.Amount.ShouldBe(Amount);
        announced.ClaimDeadline.ShouldBe(Now.AddSeconds(30));
        withdrawal.HoldReference.ShouldBe("hold-1");
    }

    [Theory]
    [InlineData(Declined)]
    [InlineData(Cancelled)]
    [InlineData(Expired)]
    public void NotAuthorized_withdrawal_announcesNothing(WithdrawalStatus status) =>
        WithdrawalTransitionTests.InStatus(status).TakeEvents().ShouldBeEmpty();

    [Theory]
    [InlineData(Capturing, 50_000)]
    [InlineData(Reversing, 0)]
    public void ProviderOperation_needed_hasItsIdentifierBeforeAnyCall(WithdrawalStatus status, long captured)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(status);

        var operation = withdrawal.ProviderOperationId;
        operation.ShouldNotBeNull();
        withdrawal.NextProviderAttemptAt.ShouldBe(Now);
        withdrawal.DispensedAmount.ShouldBe(new Money(captured, Currency.PLN));

        withdrawal.RetryProviderOperation(Now);

        withdrawal.ProviderOperationId.ShouldBe(operation);
        withdrawal.NextProviderAttemptAt.ShouldBe(Now.AddSeconds(2));
    }

    [Theory]
    [InlineData(AwaitingAuthorization, 120)]
    [InlineData(Authorized, 30)]
    [InlineData(Dispensing, 90)]
    [InlineData(DispenseUnknown, 900)]
    [InlineData(Expired, null)]
    [InlineData(Capturing, null)]
    [InlineData(Reversing, null)]
    [InlineData(Completed, null)]
    [InlineData(ReconciliationRequired, null)]
    public void Status_reached_hasItsDeadline(WithdrawalStatus status, int? seconds) =>
        WithdrawalTransitionTests.InStatus(status).DeadlineAt.ShouldBe(seconds is null ? null : Now.AddSeconds(seconds.Value));

    [Theory]
    [InlineData(50_000, Capturing)]
    [InlineData(0, Reversing)]
    [InlineData(50_001, ReconciliationRequired)]
    public void FirstReport_afterEveryDeadline_stillDecides(long dispensed, WithdrawalStatus expected)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(DispenseUnknown);
        withdrawal.PassDeadline(Now, Times);
        withdrawal.ReconciliationReason.ShouldBe(ReconciliationReason.ReportMissing);

        withdrawal.ReportDispense(new Money(dispensed, Currency.PLN), "device", Now).IsSuccess.ShouldBeTrue();

        withdrawal.Status.ShouldBe(expected);
        withdrawal.ReconciliationReason.ShouldBe(expected is ReconciliationRequired ? ReconciliationReason.ImpossibleResult : null);
    }

    [Fact]
    public void Contradiction_afterEveryDeadline_leavesTheDecisionToAPerson()
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(DispenseUnknown);
        withdrawal.PassDeadline(Now, Times);

        withdrawal.ContradictDispense(Amount, "device", Now);
        withdrawal.ReportDispense(new Money(0, Currency.PLN), "device", Now).IsSuccess.ShouldBeFalse();

        withdrawal.Status.ShouldBe(ReconciliationRequired);
        withdrawal.ReconciliationReason.ShouldBe(ReconciliationReason.ContradictoryResult);
        withdrawal.ProviderOperationId.ShouldBeNull();
    }

    [Fact]
    public void ProviderOperation_unknownManyTimes_isRepeatedAtMostEveryFiveMinutes()
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(Capturing);

        for (var i = 0; i < 100; i++)
        {
            withdrawal.RetryProviderOperation(Now);
        }

        withdrawal.Status.ShouldBe(Capturing);
        withdrawal.NextProviderAttemptAt.ShouldBe(Now.AddMinutes(5));
    }

    [Theory]
    [InlineData(Completed)]
    [InlineData(Reversed)]
    [InlineData(ReconciliationRequired)]
    public void ProviderOperation_finishedOrImpossible_isNotScheduled(WithdrawalStatus status) =>
        WithdrawalTransitionTests.InStatus(status).NextProviderAttemptAt.ShouldBeNull();

    [Theory]
    [InlineData(Capturing)]
    [InlineData(Completed)]
    public void SameResult_repeated_leavesNoTrace(WithdrawalStatus status)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(status);
        var entries = withdrawal.History.Count;

        withdrawal.ReportDispense(Amount, "device", Now).Error.Code.ShouldBe("invalid_transition");

        withdrawal.History.Count.ShouldBe(entries);
    }

    [Theory]
    [InlineData(Capturing, 49_999)]
    [InlineData(Reversing, 1)]
    [InlineData(Completed, 0)]
    [InlineData(Reversed, 50_000)]
    [InlineData(ReconciliationRequired, 49_999)]
    [InlineData(Cancelled, 50_000)]
    public void OtherResult_afterTheFirst_isKeptAsEvidenceOnly(WithdrawalStatus status, long minorUnits)
    {
        var withdrawal = WithdrawalTransitionTests.InStatus(status);
        var (dispensed, operation) = (withdrawal.DispensedAmount, withdrawal.ProviderOperationId);

        withdrawal.ReportDispense(new Money(minorUnits, Currency.PLN), "device", Now);

        var evidence = withdrawal.History[^1];
        evidence.Name.ShouldBe("contradictory_result");
        evidence.From.ShouldBe(status);
        evidence.To.ShouldBe(status);
        evidence.Actor.ShouldBe("device");
        evidence.Amount.ShouldBe(new Money(minorUnits, Currency.PLN));
        withdrawal.DispensedAmount.ShouldBe(dispensed);
        withdrawal.ProviderOperationId.ShouldBe(operation);
    }

    [Fact]
    public void History_ofSuccessfulWithdrawal_tellsWhoDidWhat() =>
        WithdrawalTransitionTests.InStatus(Completed).History
            .Select(entry => (entry.Sequence, entry.Name, entry.From, entry.To, entry.Actor))
            .ShouldBe([
                (1, "authorized", AwaitingAuthorization, Authorized, "bank"),
                (2, "dispensing_started", Authorized, Dispensing, "device"),
                (3, "dispensed", Dispensing, Capturing, "device"),
                (4, "provider_confirmed", Capturing, Completed, "system"),
            ]);
}
