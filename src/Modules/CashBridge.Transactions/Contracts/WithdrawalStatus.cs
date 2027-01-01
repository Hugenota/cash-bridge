namespace CashBridge.Transactions.Contracts;

/// <summary>The names are part of the Partner API and of the database.</summary>
public enum WithdrawalStatus
{
    AwaitingAuthorization,
    Declined,
    Cancelled,
    Expired,

    /// <summary>The funds are held and the device has not claimed the command yet.</summary>
    Authorized,

    /// <summary>The device has claimed the command. Only evidence decides from now on, never time.</summary>
    Dispensing,

    /// <summary>The device has not reported in time. The funds stay on hold, and a late report still decides.</summary>
    DispenseUnknown,

    /// <summary>The provider is asked to take the dispensed amount.</summary>
    Capturing,

    /// <summary>The provider is asked to release the hold.</summary>
    Reversing,

    Completed,
    Reversed,

    /// <summary>The evidence is missing or contradictory, so a person decides.</summary>
    ReconciliationRequired,

    /// <summary>Settled outside the platform, which moves nothing any more.</summary>
    SettledManually,
}
