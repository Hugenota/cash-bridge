using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashBridge.Transactions;

/// <summary>
/// Moves withdrawals on when their time is up. The deadlines are in the database, so they survive a restart. Time alone
/// never releases funds: that needs a proof from the Devices module that the command can no longer be taken over.
/// </summary>
internal sealed partial class WithdrawalDeadlines(
    IServiceScopeFactory scopes, IOptions<WithdrawalTimes> times, TimeProvider clock, ILogger<WithdrawalDeadlines> logger)
{
    public async Task RunDueAsync(CancellationToken cancellationToken)
    {
        // Every withdrawal has its own transaction, and a failure of one must not hold the others back.
        foreach (var id in await FindDueAsync(cancellationToken))
        {
            try
            {
                await PassAsync(id, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailed(exception, id.Value);
            }
        }
    }

    private async Task<List<TransactionId>> FindDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var now = clock.GetUtcNow();

        return await scope.ServiceProvider.GetRequiredService<TransactionsDbContext>().Withdrawals
            .Where(w => w.DeadlineAt <= now)
            .OrderBy(w => w.DeadlineAt)
            .Select(w => w.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task PassAsync(TransactionId id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var withdrawal = (await context.FindForUpdateAsync(id, cancellationToken))!;
        var now = clock.GetUtcNow();
        if (!(withdrawal.DeadlineAt <= now))
        {
            // Somebody was faster.
            return;
        }

        if (withdrawal.Status is WithdrawalStatus.Authorized)
        {
            var orders = scope.ServiceProvider.GetRequiredService<DispenseOrders>();
            if (!(await orders.CancelAsync(withdrawal, WithdrawalTransaction.System, now, cancellationToken)).IsSuccess)
            {
                // The device took the command over in time, and only the message about it is late.
                withdrawal.StartDispensing(WithdrawalTransaction.System, now, times.Value);
            }
        }
        else
        {
            withdrawal.PassDeadline(now, times.Value);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (withdrawal.Status is WithdrawalStatus.DispenseUnknown or WithdrawalStatus.ReconciliationRequired)
        {
            LogReportMissing(id.Value, withdrawal.DeviceId.Value, withdrawal.Status);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Device {DeviceId} has not reported the result of transaction {TransactionId}. Its status is now {Status}, and the funds stay on hold.")]
    private partial void LogReportMissing(Guid transactionId, Guid deviceId, WithdrawalStatus status);

    [LoggerMessage(LogLevel.Error, "The deadline of transaction {TransactionId} could not be handled and will be tried again.")]
    private partial void LogFailed(Exception exception, Guid transactionId);
}
