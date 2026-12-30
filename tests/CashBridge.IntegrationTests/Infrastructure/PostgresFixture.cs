using Npgsql;
using Respawn;
using Testcontainers.PostgreSql;

namespace CashBridge.IntegrationTests.Infrastructure;

/// <summary>One PostgreSQL container for all tests in the API collection. It starts only when such a test runs.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string Image = "postgres:18";

    // Tests of competing requests leave up to 100 idle connections in the pool of the shared database. That is also
    // the default limit of the server, so tests with a database of their own could not connect.
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithCommand("-c", "max_connections=300")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    /// <summary>Deletes the rows of all tables in all schemas, except the migration history.</summary>
    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Respawn refuses to work on a database without tables.
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT FROM pg_tables
                WHERE schemaname NOT IN ('pg_catalog', 'information_schema') AND tablename <> '__EFMigrationsHistory')
            """,
            connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
        {
            return;
        }

        // Tests may delete history that the application may not. The setting ends with this connection.
        await using var disableTriggers = new NpgsqlCommand("SET session_replication_role = replica", connection);
        await disableTriggers.ExecuteNonQueryAsync(cancellationToken);

        var respawner = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Postgres,
            TablesToIgnore = ["__EFMigrationsHistory"],
        });
        await respawner.ResetAsync(connection);
    }
}
