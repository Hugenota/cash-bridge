extern alias ProviderSimulator;

using System.Net;
using System.Net.Sockets;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using ProviderSimulator::CashBridge.Simulators.Provider.Bank;

namespace CashBridge.IntegrationTests.ProviderSimulator;

public sealed class BankHealthTests(PostgresFixture postgres) : BankTest(postgres)
{
    [Fact]
    public async Task Database_lost_failsOnlyReadiness()
    {
        using var client = Bank.CreateClient();
        (await ProbeAsync(client, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await ProbeAsync(client, "/health/ready")).ShouldBe(HttpStatusCode.OK);

        await DropDatabaseAsync();

        (await ProbeAsync(client, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await ProbeAsync(client, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Database_frozen_doesNotHoldTheReadinessCheck()
    {
        // The system accepts the connection, but nobody ever answers. The driver itself would wait without a limit.
        using var frozen = new TcpListener(IPAddress.Loopback, 0);
        frozen.Start();
        var port = ((IPEndPoint)frozen.LocalEndpoint).Port;
        var check = new BankDatabaseCheck(new FrozenDatabase(new DbContextOptionsBuilder<BankDbContext>()
            .UseNpgsql($"Host=127.0.0.1;Port={port};Database=none;Username=none;Password=none;Timeout=0").Options));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(() =>
            check.CheckHealthAsync(new HealthCheckContext(), limit.Token).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken));

        Bank.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .ShouldHaveSingleItem().Timeout.ShouldBe(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task FirstStart_opensDemoAccountsInBothCurrencies()
    {
        var accounts = await Payments.GetAccountsAsync(CancellationToken);

        accounts.Select(account => account.Currency).ShouldBe(["PLN", "EUR"], ignoreOrder: true);
        accounts.ShouldAllBe(account => account.Available >= 50_000);
    }

    [Theory]
    [InlineData("Production", "http://api.cashbridge.test", false)]
    [InlineData("Production", "https://api.cashbridge.test", true)]
    [InlineData("Production", "ftp://api.cashbridge.test", false)]
    [InlineData("Development", "http://api.cashbridge.test", true)]
    [InlineData("Development", "api.cashbridge.test", false)]
    public async Task CashBridgeAddress_checkedAtStart_mustBeHttpsOutsideDevelopment(string environment, string address, bool accepted)
    {
        await using var bank = Bank.WithWebHostBuilder(
            host => host.UseEnvironment(environment).UseSetting("CashBridge:BaseAddress", address));

        var start = Record.Exception(() => bank.Services);

        (start is null).ShouldBe(accepted, start?.Message);
        if (!accepted)
        {
            start.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("CashBridge:BaseAddress");
        }
    }

    private sealed class FrozenDatabase(DbContextOptions<BankDbContext> options) : IDbContextFactory<BankDbContext>
    {
        public BankDbContext CreateDbContext() => new(options);
    }

    private static async Task<HttpStatusCode> ProbeAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        return response.StatusCode;
    }
}
