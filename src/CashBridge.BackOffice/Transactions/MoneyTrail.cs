using CashBridge.BackOffice.Platform;
using CashBridge.Ui;

namespace CashBridge.BackOffice.Transactions;

/// <summary>Why there is no amount to show.</summary>
internal enum MoneyState
{
    Unknown,
    InProgress,
    BeingReleased,

    /// <summary>People settled it outside the system.</summary>
    Outside,
}

/// <summary>One place where the money can be: an amount, or the reason why there is none.</summary>
internal readonly record struct MoneyPlace(Money? Amount, MoneyState State = default)
{
    public static implicit operator MoneyPlace(MoneyState state) => new(null, state);
}

/// <summary>Where the money of a withdrawal is. It never guesses: what the API did not say is unknown, and never zero.</summary>
internal sealed record MoneyTrail(MoneyPlace Held, MoneyPlace PaidOut, MoneyPlace Taken)
{
    /// <param name="status">The state of the withdrawal.</param>
    /// <param name="ordered">The amount that the customer asked for.</param>
    /// <param name="dispensed">The amount that the ATM reported, or null when there is no report.</param>
    public static MoneyTrail Of(TransactionStatus status, Money ordered, Money? dispensed)
    {
        var none = new MoneyPlace(ordered with { MinorUnits = 0 });
        var all = new MoneyPlace(ordered);
        var reported = new MoneyPlace(dispensed);

        return status switch
        {
            TransactionStatus.AwaitingAuthorization or TransactionStatus.Declined or TransactionStatus.Cancelled
                or TransactionStatus.Expired or TransactionStatus.Reversed => new(none, none, none),
            TransactionStatus.Authorized => new(all, none, none),
            TransactionStatus.Dispensing => new(all, MoneyState.InProgress, none),
            TransactionStatus.DispenseUnknown => new(all, MoneyState.Unknown, none),
            TransactionStatus.Capturing => new(all, reported, MoneyState.InProgress),
            TransactionStatus.Completed => new(none, reported, reported),
            TransactionStatus.Reversing => new(MoneyState.BeingReleased, none, none),
            TransactionStatus.ReconciliationRequired => new(MoneyState.Unknown, reported, MoneyState.Unknown),
            TransactionStatus.SettledManually => new(MoneyState.Outside, MoneyState.Outside, MoneyState.Outside),
            _ => new(MoneyState.Unknown, MoneyState.Unknown, MoneyState.Unknown),
        };
    }
}
