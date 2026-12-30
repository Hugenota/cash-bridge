extern alias DeviceSimulator;
extern alias ProviderSimulator;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>Who may cause failures of the bank, and the one that concerns its messages to CashBridge.</summary>
public sealed class BankFailureTests(PostgresFixture postgres) : BankTest(postgres)
{
    [Theory]
    [InlineData("", 1)]
    [InlineData("?newKey=true", 2)]
    public async Task DuplicateCallback_armed_sendsTheConsentTwice(string settings, int keys)
    {
        await using var demo = Demo();
        using var client = demo.CreateClient();
        using (var armed = await client.PutAsync(new Uri("/failures/DuplicateCallback" + settings, UriKind.Relative), null, CancellationToken))
        {
            armed.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var payments = (PaymentService)demo.Services.GetService(typeof(PaymentService))!;
        var account = await OpenAccountAsync(100_000);
        var scanned = await payments.ScanAsync(account, QrPrefix + CashBridgeStub.Token, CancellationToken);

        var outcome = await payments.ApproveAsync(scanned.Payment!.Id, Pin, CancellationToken);

        outcome.ErrorCode.ShouldBeNull();
        var consents = CashBridge.Requests.Where(request => request.Path.EndsWith("authorize", StringComparison.Ordinal)).ToList();
        consents.Count.ShouldBe(2);
        consents.Select(request => request.IdempotencyKey).Distinct().Count().ShouldBe(keys);
        (await ArmedAsync(client)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ArmedFailures_cleared_areGone()
    {
        await using var demo = Demo();
        using var client = demo.CreateClient();
        using var first = await client.PutAsync(new Uri("/failures/Timeout?performed=false", UriKind.Relative), null, CancellationToken);
        using var second = await client.PutAsync(new Uri("/failures/Slow?seconds=7", UriKind.Relative), null, CancellationToken);
        (await ArmedAsync(client)).ShouldBe(["Slow", "Timeout"], ignoreOrder: true);

        using var cleared = await client.DeleteAsync(new Uri("/failures", UriKind.Relative), CancellationToken);

        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ArmedAsync(client)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Nothing")]
    [InlineData("0")]
    [InlineData("Slow?seconds=0")]
    [InlineData("Slow?seconds=99999")]
    [InlineData("Timeout?performed=maybe")]
    public async Task UnknownFailureOrSetting_isRefused(string failure)
    {
        await using var demo = Demo();
        using var client = demo.CreateClient();

        using var response = await client.PutAsync(new Uri("/failures/" + failure, UriKind.Relative), null, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>SYS-9. Whoever forgets the setting gets a simulator that nobody can break from outside.</summary>
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Controls_withoutTheSetting_doNotExist(string environment)
    {
        await using var bank = Bank.WithWebHostBuilder(host => host.UseSetting("environment", environment));
        await using var device = new WebApplicationFactory<DeviceSimulator::Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("environment", environment);
            host.UseSetting("CashBridge:BaseAddress", "https://api.cashbridge.test");
            host.UseSetting("Device:DataDirectory", Directory.CreateTempSubdirectory("atm-").FullName);
            host.UseSetting("Device:ListensToHub", "false");
        });
        foreach (var (client, failure) in new[] { (bank.CreateClient(), "Timeout"), (device.CreateClient(), "JamBeforeDispense") })
        {
            using var put = await client.PutAsync(new Uri("/failures/" + failure, UriKind.Relative), null, CancellationToken);
            using var get = await client.GetAsync(new Uri("/failures", UriKind.Relative), CancellationToken);
            using var delete = await client.DeleteAsync(new Uri("/failures", UriKind.Relative), CancellationToken);

            // The page of the simulator answers unknown addresses, but only to GET and HEAD, so other methods get 405.
            get.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            new[] { put.StatusCode, delete.StatusCode }.ShouldAllBe(status => status == HttpStatusCode.NotFound || status == HttpStatusCode.MethodNotAllowed);
            client.Dispose();
        }
    }

    private WebApplicationFactory<ProviderSimulator::Program> Demo() =>
        Bank.WithWebHostBuilder(host => host.UseSetting("Demo:Failures", "true"));

    private static async Task<List<string>> ArmedAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonElement>("/failures", CancellationToken)).EnumerateObject().Select(failure => failure.Name)];
}
