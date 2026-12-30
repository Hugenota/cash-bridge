using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

internal sealed class WithdrawalDisputes(
    TransactionsDbContext context, IDispenseCommands commands, TimeProvider clock) : IWithdrawalDisputes
{
    public async Task<DisputedWithdrawal?> FindAsync(TransactionId id, CancellationToken cancellationToken)
    {
        // One statement reads both, so the refusal always belongs to the status.
        var withdrawal = await context.Withdrawals.AsNoTracking().AsSingleQuery()
            .Include(w => w.History)
            .SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (withdrawal is null)
        {
            return null;
        }

        var nothing = new Money(0, withdrawal.Amount.Currency);
        var (captured, held) = withdrawal.Status switch
        {
            WithdrawalStatus.Completed => (withdrawal.DispensedAmount, nothing),
            WithdrawalStatus.Capturing or WithdrawalStatus.Reversing or WithdrawalStatus.SettledManually => (default(Money?), default(Money?)),
            WithdrawalStatus.Reversed => (nothing, nothing),
            // A refused operation has moved nothing, but the hold may be gone.
            _ when withdrawal.ProviderOperationId is not null => (nothing, null),
            _ => (nothing, withdrawal.HoldReference is null ? nothing : withdrawal.Amount),
        };

        return new DisputedWithdrawal(
            withdrawal.Id,
            withdrawal.StatusAt(clock.GetUtcNow()),
            withdrawal.HistoryLength,
            withdrawal.SettledSequence,
            withdrawal.Amount,
            withdrawal.DeviceId,
            withdrawal.ProviderId,
            withdrawal.CommandId,
            withdrawal.History.Any(entry => entry.Name == WithdrawalTransaction.Claimed),
            withdrawal.HoldReference,
            withdrawal.DispensedAmount,
            withdrawal.RetractedAmount,
            captured,
            held,
            withdrawal.History.Where(entry => entry.Name == WithdrawalTransaction.Rejected).MaxBy(entry => entry.Sequence)?.Reason);
    }

    /// <summary>
    /// The device must not be able to get the command again after a decision, so the command is closed first. If the process
    /// stops in between, the decision is carried out again and closing has no second effect.
    /// </summary>
    public async Task<Result> DecideAsync(WithdrawalDecision decision, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var withdrawal = await context.FindForUpdateAsync(decision.TransactionId, cancellationToken)
            ?? throw new InvalidOperationException($"There is a decision about the unknown transaction {decision.TransactionId.Value}.");
        if (withdrawal.CanDecide(decision) is { IsSuccess: false } refusal)
        {
            return refusal;
        }

        if (withdrawal.DecisionId != decision.Id
            && withdrawal.CommandId is { } command
            && await commands.CloseAsync(command, cancellationToken) is CloseAnswer.AlreadyReported
            && !withdrawal.IsResultKnown)
        {
            // The answer that everybody is waiting for is already in the other module, and its event is on the way.
            return WithdrawalTransaction.EvidenceChanged;
        }

        withdrawal.Decide(decision, clock.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Result.Success;
    }
}
