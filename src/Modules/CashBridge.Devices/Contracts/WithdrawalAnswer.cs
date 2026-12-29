namespace CashBridge.Devices.Contracts;

public enum WithdrawalAnswer
{
    /// <summary>The device can no longer take the command over.</summary>
    Withdrawn,

    /// <summary>Too late: the device took the command over and may be paying out. Wait for its result.</summary>
    AlreadyClaimed,
}
