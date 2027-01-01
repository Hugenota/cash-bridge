using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashBridge.Transactions;

/// <summary>
/// Moves a withdrawal along with what the device has proved. The events may arrive in any order, so a step that is no
/// longer possible is skipped.
/// </summary>
[EventHandlerName("transactions.follow_dispense")]
internal sealed partial class DispenseProgress(
    TransactionsDbContext context,
    DispenseOrders orders,
    IOptions<WithdrawalTimes> times,
    TimeProvider clock,
    ILogger<DispenseProgress> logger)
    : IIntegrationEventHandler<DispenseClaimed>,
        IIntegrationEventHandler<DispenseWithdrawn>,
        IIntegrationEventHandler<DispenseReported>,
        IIntegrationEventHandler<DispenseContradicted>
{
    public Task HandleAsync(DispenseClaimed integrationEvent, CancellationToken cancellationToken) => ChangeAsync(
        integrationEvent.TransactionId,
        (withdrawal, now) => withdrawal.StartDispensing(Actor(integrationEvent.DeviceId), now, times.Value),
        cancellationToken);

    /// <summary>Usually the request that took the command back has already made this step.</summary>
    public Task HandleAsync(DispenseWithdrawn integrationEvent, CancellationToken cancellationToken) => ChangeAsync(
        integrationEvent.TransactionId,
        (withdrawal, now) => withdrawal.ReverseUnclaimed("system", now),
        cancellationToken);

    public Task HandleAsync(DispenseReported integrationEvent, CancellationToken cancellationToken) => ChangeAsync(
        integrationEvent.TransactionId,
        (withdrawal, now) =>
        {
            if (!withdrawal.ReportDispense(
                    integrationEvent.Dispensed,
                    Actor(integrationEvent.DeviceId),
                    now,
                    integrationEvent.Retracted,
                    integrationEvent.JournalSequence).IsSuccess)
            {
                LogContradiction(withdrawal.Id.Value, integrationEvent.Dispensed.MinorUnits, withdrawal.Status);
            }
        },
        cancellationToken);

    public Task HandleAsync(DispenseContradicted integrationEvent, CancellationToken cancellationToken) => ChangeAsync(
        integrationEvent.TransactionId,
        async (withdrawal, now) =>
        {
            // Cash may already be out, so nobody may pay it out again while a person decides.
            if (withdrawal.Status is Contracts.WithdrawalStatus.Authorized
                && await orders.TakeBackAsync(withdrawal, cancellationToken) is WithdrawalAnswer.AlreadyClaimed)
            {
                // Only the message about it is late. The result still comes and is added to the evidence.
                withdrawal.StartDispensing(Actor(integrationEvent.DeviceId), now, times.Value);
            }

            withdrawal.ContradictDispense(
                integrationEvent.Dispensed, Actor(integrationEvent.DeviceId), now, integrationEvent.JournalSequence);
            LogContradiction(withdrawal.Id.Value, integrationEvent.Dispensed.MinorUnits, withdrawal.Status);
        },
        cancellationToken);

    private static string Actor(DeviceId device) => $"device:{device.Value}";

    private Task ChangeAsync(
        TransactionId id, Action<WithdrawalTransaction, DateTimeOffset> change, CancellationToken cancellationToken) => ChangeAsync(
        id,
        (withdrawal, now) =>
        {
            change(withdrawal, now);

            return Task.CompletedTask;
        },
        cancellationToken);

    private async Task ChangeAsync(
        TransactionId id, Func<WithdrawalTransaction, DateTimeOffset, Task> change, CancellationToken cancellationToken)
    {
        var withdrawal = await context.FindForUpdateAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"A device has a command of the unknown transaction {id.Value}.");
        await change(withdrawal, clock.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning,
        "A result of the device contradicts what is known about transaction {TransactionId}: {Dispensed} minor units, status {Status}. A person has to look at it.")]
    private partial void LogContradiction(Guid transactionId, long dispensed, Contracts.WithdrawalStatus status);
}
