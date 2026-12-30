using CashBridge.Simulators.Provider.Bank;

namespace CashBridge.Simulators.Provider.Customers;

internal enum PaymentStatus
{
    /// <summary>The customer sees the amount, the operator and the address, and decides.</summary>
    AwaitingConsent,

    /// <summary>The funds are on hold, but it is not known yet whether CashBridge accepted the consent.</summary>
    Authorizing,

    /// <summary>CashBridge has the consent. The device may be paying out.</summary>
    Approved,

    /// <summary>The customer or the bank said no.</summary>
    Declined,

    /// <summary>CashBridge did not accept the consent, for example because it came too late.</summary>
    Refused,

    /// <summary>The withdrawal was cancelled at the device before the customer decided. No funds were held.</summary>
    Cancelled,

    /// <summary>The funds were taken. Seen only in <see cref="PaymentView"/>, because it follows from the hold.</summary>
    Completed,

    /// <summary>The funds are free again. Seen only in <see cref="PaymentView"/>, because it follows from the hold.</summary>
    Returned,
}

internal enum DeclineReason
{
    /// <summary>The customer refused.</summary>
    Customer,

    /// <summary>The bank refused, because the account has too little.</summary>
    InsufficientFunds,

    /// <summary>The bank refused, because the account has another currency.</summary>
    CurrencyMismatch,
}

/// <summary>One scanned withdrawal, as the customer's application sees it.</summary>
internal sealed class Payment
{
    public const int MaxOperatorName = 200;
    public const int MaxDeviceAddress = 300;

    private Payment()
    {
    }

    public Guid Id { get; private init; }

    public Guid AccountId { get; private init; }

    /// <summary>The identifier given by CashBridge.</summary>
    public Guid TransactionId { get; private init; }

    public long Amount { get; private init; }

    public string Currency { get; private init; } = null!;

    public string OperatorName { get; private init; } = null!;

    public string DeviceAddress { get; private init; } = null!;

    public DateTimeOffset CreatedAt { get; private init; }

    /// <summary>The end of the time for consent.</summary>
    public DateTimeOffset ExpiresAt { get; private init; }

    public PaymentStatus Status { get; private set; }

    /// <summary>Set only for <see cref="PaymentStatus.Declined"/>.</summary>
    public DeclineReason? DeclineReason { get; private set; }

    /// <summary>When the bank last asked CashBridge about the payment: about a consent without an answer, or about a cancellation.</summary>
    public DateTimeOffset? CheckedAt { get; private set; }

    public Guid? HoldId { get; private set; }

    public Hold? Hold { get; private set; }

    public static Payment Scanned(
        Guid accountId,
        Guid transactionId,
        long amount,
        string currency,
        string operatorName,
        string deviceAddress,
        DateTimeOffset expiresAt,
        DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(),
            AccountId = accountId,
            TransactionId = transactionId,
            Amount = amount,
            Currency = currency,
            OperatorName = operatorName,
            DeviceAddress = deviceAddress,
            ExpiresAt = expiresAt,
            CreatedAt = now,
        };

    public void Authorize(Hold hold) => (Status, Hold) = (PaymentStatus.Authorizing, hold);

    public void Decline(DeclineReason reason) => (Status, DeclineReason) = (PaymentStatus.Declined, reason);

    public void Cancel() => Status = PaymentStatus.Cancelled;

    public void Approve() => Status = PaymentStatus.Approved;

    public void Refuse()
    {
        Status = PaymentStatus.Refused;
        if (Hold!.Status == HoldStatus.Active)
        {
            Hold.Release();
        }
    }
}
