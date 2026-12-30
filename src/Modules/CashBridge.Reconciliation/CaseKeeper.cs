using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Reconciliation;

/// <summary>
/// Opens and closes cases along with what happens to transactions. The events may arrive in any order, so what is already
/// settled is asked about and not guessed.
/// </summary>
[EventHandlerName("reconciliation.keep_cases")]
internal sealed class CaseKeeper(ReconciliationDbContext context, IWithdrawalDisputes withdrawals, TimeProvider clock)
    : IIntegrationEventHandler<WithdrawalDisputed>,
        IIntegrationEventHandler<DisputeSettled>,
        IIntegrationEventHandler<JournalBroken>
{
    public async Task HandleAsync(WithdrawalDisputed integrationEvent, CancellationToken cancellationToken)
    {
        if (await context.FindOpenForUpdateAsync(integrationEvent.TransactionId, cancellationToken) is { } open)
        {
            open.Add(integrationEvent);

            return;
        }

        var withdrawal = await FindAsync(integrationEvent.TransactionId, cancellationToken);
        if (withdrawal.SettledSequence < integrationEvent.Sequence)
        {
            // When another event opens the case at the same moment, the index refuses this one and it comes again.
            context.Add(ReconciliationCase.Open(withdrawal, integrationEvent));
        }
    }

    public async Task HandleAsync(DisputeSettled integrationEvent, CancellationToken cancellationToken) =>
        (await context.FindOpenForUpdateAsync(integrationEvent.TransactionId, cancellationToken))?.Settle(integrationEvent);

    /// <summary>
    /// A broken journal concerns the device. For a person it matters where a decision is still needed. A withdrawal that has
    /// no case yet gets one at its deadline, and the screen shows the state of the journal then.
    /// </summary>
    public async Task HandleAsync(JournalBroken integrationEvent, CancellationToken cancellationToken)
    {
        var transactions = await context.Cases
            .Where(c => c.DeviceId == integrationEvent.DeviceId && c.Status != CaseStatus.Closed)
            .OrderBy(c => c.Id)
            .Select(c => c.TransactionId)
            .ToListAsync(cancellationToken);
        foreach (var transaction in transactions)
        {
            (await context.FindOpenForUpdateAsync(transaction, cancellationToken))
                ?.AddBrokenJournal(integrationEvent.Reason, integrationEvent.FromSequence, clock.GetUtcNow());
        }
    }

    private async Task<DisputedWithdrawal> FindAsync(TransactionId id, CancellationToken cancellationToken) =>
        await withdrawals.FindAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"There is a dispute about the unknown transaction {id.Value}.");
}
