namespace CashBridge.Simulators.Provider.Bank;

internal enum HoldStatus
{
    Active,
    Captured,
    Released,
}

/// <summary>Funds reserved for one withdrawal. After <see cref="ExpiresAt"/> they are free again, without any job.</summary>
internal sealed class Hold
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private Hold()
    {
    }

    public Guid Id { get; private init; }

    public Guid AccountId { get; private init; }

    public long Amount { get; private init; }

    public string Currency { get; private init; } = null!;

    public DateTimeOffset ExpiresAt { get; private init; }

    public HoldStatus Status { get; private set; }

    public long? CapturedAmount { get; private set; }

    public static Hold Place(Account account, long amount, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        AccountId = account.Id,
        Amount = amount,
        Currency = account.Currency,
        ExpiresAt = now + Lifetime,
    };

    /// <summary>Returns the reason why the hold cannot be used any more, or null when it can.</summary>
    public string? WhyClosed(DateTimeOffset now) => Status switch
    {
        HoldStatus.Captured => "hold_captured",
        HoldStatus.Released => "hold_released",
        _ => ExpiresAt <= now ? "hold_expired" : null,
    };

    public void Capture(long amount) => (Status, CapturedAmount) = (HoldStatus.Captured, amount);

    public void Release() => Status = HoldStatus.Released;
}
