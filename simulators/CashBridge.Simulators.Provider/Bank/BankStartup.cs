using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CashBridge.Simulators.Provider.Bank;

/// <summary>Prepares the database before the application accepts requests. The simulator always runs as one instance.</summary>
internal sealed class BankStartup(IDbContextFactory<BankDbContext> contexts) : IHostedService
{
    /// <summary>Printed in the documentation on purpose: the accounts are fictional and hold no real money.</summary>
    private const string DemoPin = "1234";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);
        if (!await db.Accounts.AnyAsync(cancellationToken))
        {
            db.AddRange(
                Account.Open("Demo account PLN", 500_000, "PLN", DemoPin),
                Account.Open("Demo account EUR", 200_000, "EUR", DemoPin));
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class BankDatabaseCheck(IDbContextFactory<BankDbContext> contexts) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        return await db.Database.CanConnectAsync(cancellationToken) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }
}
