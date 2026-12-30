using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CashBridge.Transactions;

/// <summary>
/// Asks providers to capture or release the held funds. The identifier of the operation is already in the database,
/// and no database transaction is open during a call. The process may therefore stop at any moment: the same operation
/// is repeated later, and the provider performs it once.
/// </summary>
internal sealed partial class ProviderOperations(
    IServiceScopeFactory scopes, IProviderGatewayRegistry providers, TimeProvider clock, ILogger<ProviderOperations> logger)
{
    private const int BatchSize = 10;

    /// <summary>Performs the operations that are due and returns their number.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken)
    {
        var due = await ReserveAsync(cancellationToken);
        await Task.WhenAll(due.Select(operation => RunAsync(operation, cancellationToken)));

        return due.Count;
    }

    private async Task<List<DueOperation>> ReserveAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var ids = await context.Database
            .SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM transactions.withdrawals
                WHERE next_provider_attempt_at <= {now}
                ORDER BY next_provider_attempt_at
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        var transactionIds = ids.ConvertAll(TransactionId.From);
        var withdrawals = await context.Withdrawals.Where(w => transactionIds.Contains(w.Id)).ToListAsync(cancellationToken);
        foreach (var withdrawal in withdrawals)
        {
            withdrawal.ReserveProviderAttempt(now);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return [.. withdrawals.Select(w => new DueOperation(
            w.Id, w.ProviderId, w.ProviderOperationId!.Value, w.HoldReference!, w.Status is WithdrawalStatus.Capturing ? w.DispensedAmount : null))];
    }

    private async Task RunAsync(DueOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            var result = await CallAsync(operation, cancellationToken);
            await SaveAsync(operation, result, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Nothing is known, so nothing is decided. The reservation runs out and the operation is repeated.
            LogOperationFailed(exception, operation.OperationId, operation.TransactionId.Value);
        }
    }

    private async Task<ProviderOperationResult> CallAsync(DueOperation operation, CancellationToken cancellationToken)
    {
        var gateway = providers.Find(operation.Provider);
        if (!gateway.IsSuccess)
        {
            // Somebody has to correct the configuration. The funds are not affected, so this is not a refusal.
            LogProviderMissing(operation.Provider.Value, operation.TransactionId.Value);

            return ProviderOperationResult.Unknown.Instance;
        }

        return operation.CaptureAmount is { } amount
            ? await gateway.Value.CaptureAsync(operation.OperationId, operation.HoldReference, amount, cancellationToken)
            : await gateway.Value.ReleaseAsync(operation.OperationId, operation.HoldReference, cancellationToken);
    }

    private async Task SaveAsync(DueOperation operation, ProviderOperationResult result, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var withdrawal = await context.FindForUpdateAsync(operation.TransactionId, cancellationToken);
        if (withdrawal?.ProviderOperationId != operation.OperationId || withdrawal.NextProviderAttemptAt is null)
        {
            // A slower repetition of an operation that has already been finished.
            return;
        }

        var now = clock.GetUtcNow();
        switch (result)
        {
            case ProviderOperationResult.Confirmed:
                withdrawal.ConfirmProviderOperation(now);
                break;
            case ProviderOperationResult.Rejected rejected:
                withdrawal.RejectProviderOperation(rejected.Code, now);
                LogOperationRejected(operation.OperationId, operation.TransactionId.Value, rejected.Code);
                break;
            default:
                withdrawal.RetryProviderOperation(now);
                LogOutcomeUnknown(operation.OperationId, operation.TransactionId.Value, withdrawal.ProviderAttempts);
                break;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    [LoggerMessage(LogLevel.Error, "Operation {OperationId} of transaction {TransactionId} failed and will be repeated.")]
    private partial void LogOperationFailed(Exception exception, Guid operationId, Guid transactionId);

    [LoggerMessage(LogLevel.Error, "Provider {ProviderId} of transaction {TransactionId} has no connection configured.")]
    private partial void LogProviderMissing(Guid providerId, Guid transactionId);

    [LoggerMessage(LogLevel.Error, "The provider refused operation {OperationId} of transaction {TransactionId}: {Reason}. A person has to decide.")]
    private partial void LogOperationRejected(Guid operationId, Guid transactionId, string reason);

    [LoggerMessage(LogLevel.Warning, "The outcome of operation {OperationId} of transaction {TransactionId} is unknown after attempt {Attempt}.")]
    private partial void LogOutcomeUnknown(Guid operationId, Guid transactionId, int attempt);

    /// <param name="TransactionId"></param>

    /// <param name="Provider"></param>
    /// <param name="OperationId"></param>
    /// <param name="HoldReference"></param>    /// <param name="CaptureAmount">Null means a release.</param>
    private sealed record DueOperation(
        TransactionId TransactionId, ParticipantId Provider, Guid OperationId, string HoldReference, Money? CaptureAmount);
}
