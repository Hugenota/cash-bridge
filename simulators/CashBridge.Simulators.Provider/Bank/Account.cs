using Microsoft.AspNetCore.Identity;

namespace CashBridge.Simulators.Provider.Bank;

/// <summary>
/// A customer's account. Every change of funds or of the PIN counter happens while its row is locked,
/// see <see cref="BankDbContext.LockAccountAsync"/>.
/// </summary>
internal sealed class Account
{
    private const int PinAttempts = 3;
    private static readonly TimeSpan PinLock = TimeSpan.FromMinutes(5);
    private static readonly PasswordHasher<Account> Hasher = new();

    private Account()
    {
    }

    public Guid Id { get; private init; }

    public string Name { get; private init; } = null!;

    /// <summary>In minor units, including the funds on hold.</summary>
    public long Balance { get; private set; }

    public string Currency { get; private init; } = null!;

    /// <summary>The only identifier of the customer that CashBridge receives.</summary>
    public string CustomerRef { get; private init; } = null!;

    public string PinHash { get; private set; } = null!;

    public int FailedPins { get; private set; }

    public DateTimeOffset? PinLockedUntil { get; private set; }

    /// <summary>Zero while the PIN is locked.</summary>
    public int PinAttemptsLeft => PinLockedUntil is null ? PinAttempts - FailedPins : 0;

    public static Account Open(string name, long balance, string currency, string pin)
    {
        var account = new Account
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Balance = balance,
            Currency = currency,
            CustomerRef = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
        };
        account.PinHash = Hasher.HashPassword(account, pin);

        return account;
    }

    /// <summary>Returns the reason of the refusal, or null when the PIN is right.</summary>
    public string? CheckPin(string pin, DateTimeOffset now)
    {
        if (PinLockedUntil > now)
        {
            return "pin_locked";
        }

        PinLockedUntil = null;
        if (Hasher.VerifyHashedPassword(this, PinHash, pin) != PasswordVerificationResult.Failed)
        {
            FailedPins = 0;

            return null;
        }

        FailedPins++;
        if (FailedPins >= PinAttempts)
        {
            FailedPins = 0;
            PinLockedUntil = now + PinLock;
        }

        return "wrong_pin";
    }

    public void Withdraw(long amount) => Balance = checked(Balance - amount);

    public void Deposit(long amount) => Balance = checked(Balance + amount);
}
