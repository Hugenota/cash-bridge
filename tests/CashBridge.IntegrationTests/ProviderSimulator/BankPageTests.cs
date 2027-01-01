extern alias ProviderSimulator;

using System.Net;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>What the browser gets from the server, before any screen is live.</summary>
public sealed class BankPageTests(PostgresFixture postgres) : BankTest(postgres)
{
    [Theory]
    [InlineData("/", HttpStatusCode.OK)]
    [InlineData("/scan", HttpStatusCode.OK)]
    [InlineData("/withdrawals", HttpStatusCode.OK)]
    [InlineData("/payments/019b6a00-0000-7000-8000-000000000001", HttpStatusCode.NotFound)]
    [InlineData("/no-such-page", HttpStatusCode.NotFound)]
    [InlineData("/demo", HttpStatusCode.NotFound)]
    [InlineData("/Error", HttpStatusCode.OK)]
    public async Task Page_opened_statesOnceThatFundsAreSimulatedAndAllowsOnlyOwnScripts(string path, HttpStatusCode expected)
    {
        using var response = await GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(CancellationToken));

        response.StatusCode.ShouldBe(expected);
        Regex.Count(html, "Funds are simulated").ShouldBe(1);
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("script-src 'self' 'nonce-");
    }

    // Anybody who sees the button can press it, so it must not be there by default.
    [Fact]
    public async Task Failures_notAllowed_leaveNoTrace()
    {
        using var account = await GetAsync("/");
        using var demo = await GetAsync("/demo");
        using var unknown = await GetAsync("/no-such-page");

        (await account.Content.ReadAsStringAsync(CancellationToken)).ShouldNotContain("/demo");
        var page = await demo.Content.ReadAsStringAsync(CancellationToken);
        page.ShouldNotContain("Failures");
        page.ShouldContain("Page not found");
        (await unknown.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("Page not found");
    }

    // The first live screen has the address the page was loaded with, so a link clicked before it must load the whole page.
    [Fact]
    public async Task Link_clickedBeforeThePageIsLive_loadsTheWholePage()
    {
        using var response = await GetAsync("/");

        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("<body data-enhance-nav=\"false\">");
    }

    // CashBridge reads these answers, so they must stay as they were before the bank had pages.
    [Fact]
    public async Task BankApi_calledWithoutKey_answersWithoutPage()
    {
        using var response = await GetAsync($"/v1/operations/{Guid.CreateVersion7()}");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    private async Task<HttpResponseMessage> GetAsync(string path)
    {
        await using var bank = Bank.WithWebHostBuilder(host => host.UseEnvironment("Production"));
        using var client = bank.CreateClient();
        // The language of the browser changes nothing.
        client.DefaultRequestHeaders.Add("Accept-Language", "pl");

        return await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
    }
}
