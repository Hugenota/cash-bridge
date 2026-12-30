using CashBridge.Simulators.Provider.Failures;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CashBridge.Simulators.Provider.Bank;

/// <summary>Performs operations ordered by CashBridge, each at most once.</summary>
internal sealed class OperationProcessor(IDbContextFactory<BankDbContext> contexts, BankFailures failures, TimeProvider clock)
{
    /// <summary>Returns the first result of this operation, also when it is repeated. Null means that the identifier belongs to another order.</summary>
    public async Task<Operation?> ProcessAsync(Guid id, OperationOrder order, CancellationToken cancellationToken)
    {
        try
        {
            return await TryProcessAsync(id, order, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The same identifier was saved in the meantime, so the second pass finds its result.
            return await TryProcessAsync(id, order, cancellationToken);
        }
    }

    public async Task<Operation?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        return await db.Operations.AsNoTracking().SingleOrDefaultAsync(operation => operation.Id == id, cancellationToken);
    }

    private async Task<Operation?> TryProcessAsync(Guid id, OperationOrder order, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var account = await LockAccountOfAsync(db, order, cancellationToken);
        if (await db.Operations.SingleOrDefaultAsync(operation => operation.Id == id, cancellationToken) is { } recorded)
        {
            return recorded.Order == order ? recorded : null;
        }

        var now = clock.GetUtcNow();
        // Recorded like any other refusal, so the bank repeats it whenever it is asked again.
        var rejection = order.Type == "capture" && failures.Take(BankFailure.RejectCapture) is not null
            ? "refused_by_bank"
            : order.Type == "credit"
            ? Credit(account, order)
            : await UseHoldAsync(db, account, order, now, cancellationToken);
        var operation = Operation.Record(id, order, rejection, now);
        db.Add(operation);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return operation;
    }

    private static async Task<Account?> LockAccountOfAsync(BankDbContext db, OperationOrder order, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(order.Target, out var target))
        {
            return null;
        }

        // The account of a hold never changes, so it is safe to read before the lock.
        var accountId = order.Type == "credit"
            ? target
            : await db.Holds.Where(hold => hold.Id == target).Select(hold => hold.AccountId).SingleOrDefaultAsync(cancellationToken);

        return await db.LockAccountAsync(accountId, cancellationToken);
    }

    private static string? Credit(Account? account, OperationOrder order)
    {
        if (account is null)
        {
            return "account_not_found";
        }

        if (account.Currency != order.Currency)
        {
            return "currency_mismatch";
        }

        if (order.Amount > long.MaxValue - account.Balance)
        {
            return "balance_limit_exceeded";
        }

        account.Deposit(order.Amount!.Value);

        return null;
    }

    private static async Task<string?> UseHoldAsync(
        BankDbContext db, Account? account, OperationOrder order, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (account is null)
        {
            return "hold_not_found";
        }

        var holdId = Guid.Parse(order.Target);
        var hold = await db.Holds.SingleAsync(h => h.Id == holdId, cancellationToken);
        if (hold.WhyClosed(now) is { } reason)
        {
            return reason;
        }

        if (order.Type == "release")
        {
            hold.Release();

            return null;
        }

        if (hold.Currency != order.Currency)
        {
            return "currency_mismatch";
        }

        if (order.Amount > hold.Amount)
        {
            return "amount_exceeds_hold";
        }

        hold.Capture(order.Amount!.Value);
        account.Withdraw(order.Amount.Value);

        return null;
    }
}
