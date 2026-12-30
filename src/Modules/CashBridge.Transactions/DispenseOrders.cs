using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Transactions;

/// <summary>Gives the command to the device after the consent, and takes it back when somebody cancels.</summary>
[EventHandlerName("transactions.order_dispense")]
internal sealed class DispenseOrders(IDispenseCommands commands) : IIntegrationEventHandler<WithdrawalAuthorized>
{
    private static readonly Error AlreadyClaimed =
        new("invalid_transition", "The device has already taken the command over. Wait for its result.");

    public Task HandleAsync(WithdrawalAuthorized integrationEvent, CancellationToken cancellationToken) => commands.OrderAsync(
        new DispenseOrder(
            integrationEvent.CommandId,
            integrationEvent.TransactionId,
            integrationEvent.DeviceId,
            integrationEvent.Amount,
            integrationEvent.ClaimDeadline),
        cancellationToken);

    /// <summary>
    /// Cancels a withdrawal whose row is locked. After the consent, the Devices module decides first, because only it knows
    /// whether cash may already be leaving the device. It never waits for this module, so the two locks cannot block each other.
    /// If the process stops in between, the event about the withdrawn command finishes the work.
    /// </summary>
    public async Task<Result> CancelAsync(
        WithdrawalTransaction withdrawal, string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (withdrawal.Status is not WithdrawalStatus.Authorized)
        {
            return withdrawal.Cancel(actor, now);
        }

        return await TakeBackAsync(withdrawal, cancellationToken) is WithdrawalAnswer.Withdrawn
            ? withdrawal.ReverseUnclaimed(actor, now)
            : AlreadyClaimed;
    }

    /// <summary>Makes sure that the device can no longer take over the command of an authorized withdrawal.</summary>
    public Task<WithdrawalAnswer> TakeBackAsync(WithdrawalTransaction withdrawal, CancellationToken cancellationToken) =>
        commands.WithdrawAsync(
            new DispenseOrder(
                withdrawal.CommandId!.Value, withdrawal.Id, withdrawal.DeviceId, withdrawal.Amount, withdrawal.ClaimDeadline!.Value),
            cancellationToken);
}
