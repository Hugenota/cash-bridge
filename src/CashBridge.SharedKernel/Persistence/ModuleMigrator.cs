using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>
/// Applies the migrations of one module before any worker or endpoint starts. Instances starting together wait for each
/// other. The lock of EF Core is not enough for that: on PostgreSQL it ends with the transaction of every single migration.
/// Without a database the application stops with an error.
/// </summary>
internal sealed class ModuleMigrator<TContext>(IServiceScopeFactory scopes) : IHostedLifecycleService
    where TContext : ModuleDbContext
{
    /// <summary>Any number, the same for all modules and versions.</summary>
    private const long LockId = 4_210_937_551;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TContext>().Database;
        // The lock belongs to the connection, so the connection must stay open until the end.
        await database.OpenConnectionAsync(cancellationToken);
        try
        {
            await database.ExecuteSqlAsync($"SELECT pg_advisory_lock({LockId})", cancellationToken);
            await database.MigrateAsync(cancellationToken);
            await database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({LockId})", cancellationToken);
        }
        finally
        {
            // After a failure the application stops, and the lock ends together with the connection.
            await database.CloseConnectionAsync();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
