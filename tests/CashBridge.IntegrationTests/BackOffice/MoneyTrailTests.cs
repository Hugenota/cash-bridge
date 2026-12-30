extern alias BackOffice;

using BackOffice::CashBridge.BackOffice.Platform;
using BackOffice::CashBridge.BackOffice.Transactions;
using CashBridge.Ui;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class MoneyTrailTests
{
    // Ordered 600, reported 500 (0 when nothing came out).
    [Theory]
    [InlineData(TransactionStatus.AwaitingAuthorization, null, "0", "0", "0")]
    [InlineData(TransactionStatus.Declined, null, "0", "0", "0")]
    [InlineData(TransactionStatus.Cancelled, null, "0", "0", "0")]
    [InlineData(TransactionStatus.Expired, null, "0", "0", "0")]
    [InlineData(TransactionStatus.Authorized, null, "600", "0", "0")]
    [InlineData(TransactionStatus.Dispensing, null, "600", "InProgress", "0")]
    [InlineData(TransactionStatus.DispenseUnknown, null, "600", "Unknown", "0")]
    [InlineData(TransactionStatus.Capturing, 500L, "600", "500", "InProgress")]
    [InlineData(TransactionStatus.Completed, 500L, "0", "500", "500")]
    [InlineData(TransactionStatus.Reversing, 0L, "BeingReleased", "0", "0")]
    [InlineData(TransactionStatus.Reversed, null, "0", "0", "0")]
    [InlineData(TransactionStatus.ReconciliationRequired, 500L, "Unknown", "500", "Unknown")]
    [InlineData(TransactionStatus.ReconciliationRequired, null, "Unknown", "Unknown", "Unknown")]
    [InlineData(TransactionStatus.SettledManually, 500L, "Outside", "Outside", "Outside")]
    // The API should always give the amount in these states. When it does not, nobody guesses.
    [InlineData(TransactionStatus.Capturing, null, "600", "Unknown", "InProgress")]
    [InlineData(TransactionStatus.Completed, null, "0", "Unknown", "Unknown")]
    // Not a withdrawal.
    [InlineData(TransactionStatus.Crediting, null, "Unknown", "Unknown", "Unknown")]
    public void Trail_ofEveryStatus_saysWhereTheMoneyIs(TransactionStatus status, long? dispensed, string held, string paidOut, string taken)
    {
        var trail = MoneyTrail.Of(status, new Money(600, "PLN"), dispensed is { } units ? new Money(units, "PLN") : null);

        Text(trail.Held).ShouldBe(held);
        Text(trail.PaidOut).ShouldBe(paidOut);
        Text(trail.Taken).ShouldBe(taken);
    }

    private static string Text(MoneyPlace place) => place.Amount is { } amount ? $"{amount.MinorUnits}" : $"{place.State}";
}
