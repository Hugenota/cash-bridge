using System.Net;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>What the browser gets from the server, before the screen is live.</summary>
public sealed class AtmPageTests(PostgresFixture postgres) : AtmTest(postgres)
{
    private bool _usesRealDispenser;

    private protected override bool UsesRealDispenser => _usesRealDispenser;

    [Theory]
    [InlineData("/", HttpStatusCode.OK)]
    [InlineData("/no-such-page", HttpStatusCode.NotFound)]
    [InlineData("/Error", HttpStatusCode.OK)]
    public async Task Page_opened_statesOnceThatFundsAreSimulatedAndAllowsOnlyOwnScripts(string path, HttpStatusCode expected)
    {
        await StartAsync(withCode: true);
        using var response = await GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(CancellationToken));

        response.StatusCode.ShouldBe(expected);
        Regex.Count(html, "Funds are simulated").ShouldBe(1);
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("script-src 'self' 'nonce-");
    }

    // The first live screen has the address the page was loaded with, so a link clicked before it must load the whole page.
    [Fact]
    public async Task Link_clickedBeforeThePageIsLive_loadsTheWholePage()
    {
        await StartAsync();
        using var response = await GetAsync("/");

        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("<body data-enhance-nav=\"false\">");
    }

    // The code of the customer is in this page, so nothing on the way may keep a copy.
    [Fact]
    public async Task PageWithCode_loaded_isNotStoredAndDoesNotSpellTheCode()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();

        using var response = await GetAsync("/");
        var html = await response.Content.ReadAsStringAsync(CancellationToken);

        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        html.ShouldContain("role=\"img\"");
        html.ShouldNotContain("secret-token");
    }

    // Blazor creates the links inside its components again when the page becomes live. The page must not lose its look then.
    [Fact]
    public async Task Theme_loaded_doesNotDependOnLiveComponents()
    {
        await StartAsync();

        using var response = await GetAsync("/");
        var html = await response.Content.ReadAsStringAsync(CancellationToken);

        var untilFirstComponent = html[..html.IndexOf("<!--Blazor:{", StringComparison.Ordinal)];
        untilFirstComponent.ShouldContain("material-base.css");
        untilFirstComponent.ShouldContain("material-wcag.css");
        untilFirstComponent.ShouldContain("tokens-light");
    }

    [Fact]
    public async Task Registration_beforeThePageIsLive_cannotBeSent()
    {
        await StartAsync();

        using var response = await GetAsync("/");
        var html = await response.Content.ReadAsStringAsync(CancellationToken);

        Regex.Match(html, "<button[^>]*type=\"submit\"[^>]*>").Value.ShouldContain("disabled");
    }

    [Fact]
    public async Task ServiceEndpoint_refusing_answersWithoutPage()
    {
        await StartAsync(withCode: true);

        using var response = await GetAsync("/service/amounts/not-a-number");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    // Anybody who sees the button can press it, so it must not be there by default.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failures_offered_onlyWhenTheSettingAllowsThem(bool isAllowed)
    {
        _usesRealDispenser = isAllowed;
        await StartAsync();

        using var response = await GetAsync("/");
        var html = await response.Content.ReadAsStringAsync(CancellationToken);

        html.Contains("Cash jam", StringComparison.Ordinal).ShouldBe(isAllowed);
        html.Contains("Failures", StringComparison.Ordinal).ShouldBe(isAllowed);
    }

    private async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var client = CreateBrowser();
        // The language of the browser changes nothing.
        client.DefaultRequestHeaders.Add("Accept-Language", "pl");

        return await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
    }
}
