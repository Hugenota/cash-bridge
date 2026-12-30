extern alias DeviceSimulator;

using System.Collections;
using System.Globalization;
using System.Net;
using System.Resources;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>What the browser gets from the server, before the screen is live.</summary>
public sealed class AtmPageTests(PostgresFixture postgres) : AtmTest(postgres)
{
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
        Regex.Count(html, "\u015arodki s\u0105 symulowane").ShouldBe(1);
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("script-src 'self' 'nonce-");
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

    [Fact]
    public void Languages_compared_haveTheSameTexts() =>
        KeysOf("pl").ShouldBe(KeysOf(string.Empty), ignoreOrder: true);

    private static List<string> KeysOf(string language) =>
        [.. new ResourceManager(typeof(AtmTexts))
            .GetResourceSet(CultureInfo.GetCultureInfo(language), createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().Select(entry => (string)entry.Key)];

    private async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var client = CreateBrowser();
        client.DefaultRequestHeaders.Add("Accept-Language", "pl");

        return await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
    }
}
