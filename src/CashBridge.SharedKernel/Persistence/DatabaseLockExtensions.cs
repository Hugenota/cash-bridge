using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CashBridge.SharedKernel.Persistence;

public static class DatabaseLockExtensions
{
    /// <summary>
    /// Waits until no other transaction holds a lock with this name. Use it when there is no row to lock yet.
    /// The lock works across all instances and ends together with the current transaction.
    /// </summary>
    public static Task LockAsync(this DatabaseFacade database, string name, CancellationToken cancellationToken) =>
        database.CurrentTransaction is null
            ? throw new InvalidOperationException("Without a transaction the lock would end immediately.")
            : database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({name}, 0))", cancellationToken);
}
