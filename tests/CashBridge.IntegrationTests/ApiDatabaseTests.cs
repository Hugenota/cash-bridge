using System.Net;
using System.Net.Sockets;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

public sealed class ApiDatabaseTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Fact]
    public async Task Api_started_appliesMigrationsInModuleSchema()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();

        (await context.Database.GetPendingMigrationsAsync(CancellationToken)).ShouldBeEmpty();
        var tables = await context.Database.SqlQuery<string>(
            $"""SELECT tablename::text AS "Value" FROM pg_tables WHERE schemaname = 'transactions'""").ToListAsync(CancellationToken);
        tables.ShouldBe(["__EFMigrationsHistory", "outbox_messages", "inbox_messages", "idempotency_keys", "withdrawals", "transaction_events"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task DatabaseLost_probed_failsOnlyReadiness(string path, HttpStatusCode expected)
    {
        (await ProbeAsync("/health/ready")).ShouldBe(HttpStatusCode.OK);

        Api.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:CashBridge"] =
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none";

        (await ProbeAsync(path)).ShouldBe(expected);
    }

    [Fact]
    public async Task DatabaseFrozen_readinessProbed_answersWithinSeconds()
    {
        // The system accepts the connection, but nobody ever answers. The driver itself would wait without a limit.
        using var frozen = new TcpListener(IPAddress.Loopback, 0);
        frozen.Start();
        Api.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:CashBridge"] =
            $"Host=127.0.0.1;Port={((IPEndPoint)frozen.LocalEndpoint).Port};Database=none;Username=none;Password=none;Timeout=0";

        var status = await ProbeAsync("/health/ready").WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

        status.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    private async Task<HttpStatusCode> ProbeAsync(string path)
    {
        using var response = await Client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        return response.StatusCode;
    }
}
