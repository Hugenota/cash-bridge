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

    /// <summary>
    /// Ends a command that a device took over without ever reporting a result. Call it before funds are released, after a
    /// person has decided that no cash came out. The device can no longer get it by repeating its claim. A result that comes
    /// later still raises its event, because it is a proof. Changes nothing for an unknown command.
    /// </summary>
    Task CloseAsync(Guid commandId, CancellationToken cancellationToken);
}
