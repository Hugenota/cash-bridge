using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Devices;

internal enum CommandStatus
{
    /// <summary>The device may take it over until the deadline.</summary>
    Pending,

    /// <summary>The device took it over. Cash may be leaving the device.</summary>
    Claimed,

    /// <summary>The binding result is known.</summary>
    Reported,

    /// <summary>Taken back in time. No cash will be paid out.</summary>
    Withdrawn,
}

/// <summary>
/// One order to pay out cash, carried out at most once. Every change happens while its row is locked, so a claim and a
/// withdrawal sent together have exactly one winner.
/// </summary>
internal sealed class DispenseCommand : AggregateRoot
{
    public const int MaxClaimKeyLength = 100;

    public Guid Id { get; private init; }

    public DeviceId DeviceId { get; private init; }

    public TransactionId TransactionId { get; private init; }

    public Money Amount { get; private init; }

    public DateTimeOffset ClaimDeadline { get; private init; }

    public DateTimeOffset CreatedAt { get; private init; }

    public CommandStatus Status { get; private set; }

    /// <summary>The <c>Idempotency-Key</c> of the claim. It tells a repeated request from another attempt.</summary>
    public string? ClaimKey { get; private set; }

    /// <summary>The binding amount, set together with <see cref="CommandStatus.Reported"/>.</summary>
    public long? DispensedMinorUnits { get; private set; }

    public bool IsClaimable(DateTimeOffset now) => Status == CommandStatus.Pending && ClaimDeadline > now;

    public bool Matches(DispenseOrder order) =>
        DeviceId == order.DeviceId && TransactionId == order.TransactionId && Amount == order.Amount;

    public Error? Claim(string key, DateTimeOffset now)
    {
        // Also for the same key: a device that asks again now has lost its journal, and must not pay out a second time.
        if (Status == CommandStatus.Reported)
        {
            return CommandErrors.AlreadyReported;
        }

        if (Status == CommandStatus.Claimed)
        {
            return ClaimKey == key ? null : CommandErrors.AlreadyClaimed;
        }

        if (!IsClaimable(now))
        {
            return CommandErrors.Expired;
        }

        (Status, ClaimKey) = (CommandStatus.Claimed, key);
        Raise(new DispenseClaimed(Id, TransactionId, DeviceId));

        return null;
    }

    public WithdrawalAnswer Withdraw()
    {
        if (Status is CommandStatus.Claimed or CommandStatus.Reported)
        {
            return WithdrawalAnswer.AlreadyClaimed;
        }

        if (Status == CommandStatus.Pending)
        {
            Status = CommandStatus.Withdrawn;
            Raise(new DispenseWithdrawn(Id, TransactionId, DeviceId));
        }

        return WithdrawalAnswer.Withdrawn;
    }

    /// <summary>Accepts the first result after a claim, and the same one again. Returns why any other cannot be true.</summary>
    public Error? Report(Money dispensed)
    {
        if (Status == CommandStatus.Claimed)
        {
            (Status, DispensedMinorUnits) = (CommandStatus.Reported, dispensed.MinorUnits);
            Raise(new DispenseReported(Id, TransactionId, DeviceId, dispensed));

            return null;
        }

        return Status != CommandStatus.Reported ? CommandErrors.NotClaimed
            : DispensedMinorUnits != dispensed.MinorUnits ? CommandErrors.ResultConflict
            : null;
    }

    public void Contradict(Money dispensed) => Raise(new DispenseContradicted(Id, TransactionId, DeviceId, dispensed));
}
