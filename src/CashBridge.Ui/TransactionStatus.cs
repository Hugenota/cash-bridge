namespace CashBridge.Ui;

/// <summary>
/// Every state of a withdrawal and of a deposit, with the names used by the API. It is a separate type, because the
/// simulators use this library and must not depend on platform code.
/// </summary>
public enum TransactionStatus
{
    // Withdrawal
    AwaitingAuthorization,
    Authorized,
    Dispensing,
    DispenseUnknown,
    Capturing,
    Reversing,
    Reversed,

    // Deposit
    AwaitingDestination,
    AwaitingCash,
    Accepting,
    AcceptanceUnknown,
    Crediting,

    // Both
    Completed,
    Declined,
    Cancelled,
    Expired,
    ReconciliationRequired,
    SettledManually,
}
