using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests;

public sealed class TestInfrastructureTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Fact]
    public async Task Database_queried_isPostgreSql18()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);

        connection.PostgreSqlVersion.Major.ShouldBe(18);
    }

    [Fact]
    public async Task DatabaseWithoutTables_reset_succeeds() =>
        await Should.NotThrowAsync(() => Postgres.ResetAsync(CancellationToken));

    [Fact]
    public async Task RelatedRowsInTwoSchemas_reset_removesRowsAndKeepsMigrationHistory()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await ExecuteAsync(connection, """
            CREATE SCHEMA probe_a;
            CREATE SCHEMA probe_b;
            CREATE TABLE probe_a.parent (id int PRIMARY KEY);
            CREATE TABLE probe_b.child (parent_id int REFERENCES probe_a.parent);
            CREATE TABLE probe_a."__EFMigrationsHistory" (id int);
            INSERT INTO probe_a.parent VALUES (1);
            INSERT INTO probe_b.child VALUES (1);
            INSERT INTO probe_a."__EFMigrationsHistory" VALUES (1);
            """);
        try
        {
            await Postgres.ResetAsync(CancellationToken);

            (await CountAsync(connection, "probe_a.parent")).ShouldBe(0);
            (await CountAsync(connection, "probe_b.child")).ShouldBe(0);
            (await CountAsync(connection, "probe_a.\"__EFMigrationsHistory\"")).ShouldBe(1);
        }
        finally
        {
            await ExecuteAsync(connection, "DROP SCHEMA probe_a, probe_b CASCADE");
        }
    }

    [Fact]
    public async Task Api_started_usesTestDatabaseAndAnswersRequests()
    {
        using var response = await Client.GetAsync(new Uri("/health/ready", UriKind.Relative), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Api.Services.GetRequiredService<IConfiguration>().GetConnectionString("CashBridge").ShouldBe(Postgres.ConnectionString);
    }

    [Fact]
    public void Clock_advanced_movesTimeSeenByApi()
    {
        var clock = Api.Services.GetRequiredService<TimeProvider>();
        var before = clock.GetUtcNow();

        Api.Clock.Advance(TimeSpan.FromSeconds(120));

        (clock.GetUtcNow() - before).ShouldBe(TimeSpan.FromSeconds(120));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string table)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);

        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }
}
