using System.Net;
using CashBridge.IntegrationTests.Infrastructure;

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
    public async Task FirstStart_opensDemoAccountsInBothCurrencies()
    {
        var accounts = await Payments.GetAccountsAsync(CancellationToken);

        accounts.Select(account => account.Currency).ShouldBe(["PLN", "EUR"], ignoreOrder: true);
        accounts.ShouldAllBe(account => account.Available >= 50_000);
    }

    private static async Task<HttpStatusCode> ProbeAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        return response.StatusCode;
    }
}
