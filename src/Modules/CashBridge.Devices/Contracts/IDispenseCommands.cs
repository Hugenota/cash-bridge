namespace CashBridge.Devices.Contracts;

/// <summary>
/// Orders for devices. Both methods save at once, may be repeated with the same order, and do not wait for the device,
/// so an event handler may call them.
/// </summary>
public interface IDispenseCommands
{
    /// <summary>Makes the command available to the device. Changes nothing when it was already ordered or withdrawn.</summary>
    Task OrderAsync(DispenseOrder order, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the command back, also after its deadline, and also before it was ordered: it will never become available then.
    /// Only the answer <see cref="WithdrawalAnswer.Withdrawn"/> proves that no cash will be paid out.
    /// </summary>
    Task<WithdrawalAnswer> WithdrawAsync(DispenseOrder order, CancellationToken cancellationToken);
}
