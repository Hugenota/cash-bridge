namespace CashBridge.Simulators.Provider.Customers;

/// <summary>Amounts are in minor units. The balance includes the funds on hold, the available amount does not.</summary>
internal sealed record AccountView(
    Guid Id, string Name, string Currency, long Balance, long Available, IReadOnlyList<HoldView> Holds);

internal sealed record HoldView(Guid Id, long Amount, DateTimeOffset ExpiresAt);

/// <summary>The paid amount is lower than the consented one when the device paid out only a part.</summary>
internal sealed record PaymentView(
    Guid Id,
    Guid AccountId,
    Guid TransactionId,
    long Amount,
    string Currency,
    string OperatorName,
    string DeviceAddress,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    PaymentStatus Status,
    DeclineReason? DeclineReason,
    long? PaidAmount)
{
    public static PaymentView From(Payment payment, DateTimeOffset now) => new(
        payment.Id,
        payment.AccountId,
        payment.TransactionId,
        payment.Amount,
        payment.Currency,
        payment.OperatorName,
        payment.DeviceAddress,
        payment.CreatedAt,
        payment.ExpiresAt,
        payment.Status is PaymentStatus.Authorizing or PaymentStatus.Approved
            ? payment.Hold!.WhyClosed(now) switch
            {
                null => payment.Status,
                "hold_captured" => PaymentStatus.Completed,
                _ => PaymentStatus.Returned,
            }
            : payment.Status,
        payment.DeclineReason,
        payment.Hold?.CapturedAmount);
}

/// <summary>
/// The payment after an action, and the reason when the action was refused. Both PIN values are given only with
/// <c>wrong_pin</c> and <c>pin_locked</c>. The third wrong PIN returns <c>wrong_pin</c> with no attempts left and the end of the lock.
/// </summary>
internal sealed record PaymentOutcome(
    PaymentView? Payment, string? ErrorCode, int? PinAttemptsLeft = null, DateTimeOffset? PinLockedUntil = null);
