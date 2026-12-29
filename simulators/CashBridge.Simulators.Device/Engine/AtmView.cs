using CashBridge.Simulators.Device.Cash;

namespace CashBridge.Simulators.Device.Engine;

/// <summary>What the screen shows. The numbers are those of the project of the screen, UI-02.</summary>
internal enum AtmScreen
{
    /// <summary>A12.</summary>
    OutOfService,

    /// <summary>A1 and A2.</summary>
    ChooseAmount,

    /// <summary>A3.</summary>
    ScanCode,

    /// <summary>A4.</summary>
    WaitForConsent,

    /// <summary>A5.</summary>
    Dispensing,

    /// <summary>A6: the whole amount was paid out.</summary>
    Dispensed,

    /// <summary>A7.</summary>
    PartlyDispensed,

    /// <summary>A8.</summary>
    NotDispensed,

    /// <summary>A9.</summary>
    ResultUnknown,

    /// <summary>A10: the customer or the bank ended it.</summary>
    Ended,

    /// <summary>A11: nobody scanned the code.</summary>
    CodeExpired,
}

/// <summary>For the service person and the log. The customer only sees that the device is out of service.</summary>
internal enum OutOfServiceReason
{
    NotRegistered,
    NoConnection,
    Suspended,
    NoCash,

    /// <summary>Something about the last withdrawal is still to be sent or asked.</summary>
    Unfinished,

    /// <summary>Notes may have left the device. Somebody has to count them.</summary>
    CashMustBeCounted,

    JournalBroken,
}

/// <summary>
/// An immutable picture of the device. Times are of the local clock. <see cref="QrContent"/> gives the right to take over the
/// session, so never log this object.
/// </summary>
internal sealed record AtmView(AtmScreen Screen)
{
    public OutOfServiceReason? Reason { get; init; }

    public long? Amount { get; init; }

    public long? Dispensed { get; init; }

    public string? QrContent { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>When a finished operation leaves the screen by itself.</summary>
    public DateTimeOffset? ReturnsAt { get; init; }

    public Guid? TransactionId { get; init; }

    public bool CanCancel { get; init; }

    /// <summary>The connection was lost during an operation.</summary>
    public bool IsReconnecting { get; init; }

    public string? OperatorName { get; init; }

    public string? Address { get; init; }

    public required string Currency { get; init; }

    /// <summary>Only the amounts that can be paid out now.</summary>
    public required IReadOnlyList<long> QuickAmounts { get; init; }

    public required Notes Cassettes { get; init; }

    public required Notes Capacity { get; init; }

    /// <summary>Hides the content of the QR code, whoever prints it.</summary>
    public override string ToString() => Reason is null ? $"{Screen}" : $"{Screen} ({Reason})";
}

/// <summary>Whether an amount can be paid out, and if not, the nearest ones that can.</summary>
internal sealed record AmountCheck(bool IsPossible, long? Lower, long? Higher);

internal enum StartAnswer
{
    Started,

    /// <summary>The device shows something else now, or cannot pay this amount out.</summary>
    NotPossible,

    /// <summary>The previous withdrawal is still open on the server. Try again in a moment.</summary>
    Busy,
}
