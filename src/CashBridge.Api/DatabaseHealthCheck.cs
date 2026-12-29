using CashBridge.SharedKernel.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace CashBridge.Api;

/// <summary>Checks the database shared by all modules. A thrown exception is reported as unhealthy.</summary>
internal sealed class DatabaseHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // The driver ignores cancellation while it waits for the first answer of the server. A frozen database would
        // hold the probe, so the check stops waiting on its own. The abandoned attempt ends with the driver's timeout.
        await QueryAsync(cancellationToken).WaitAsync(cancellationToken);

        return HealthCheckResult.Healthy();
    }

    private async Task QueryAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString(ModuleDatabaseExtensions.ConnectionStringName));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);
    }
}
