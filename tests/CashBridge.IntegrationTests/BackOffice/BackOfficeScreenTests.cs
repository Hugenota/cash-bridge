extern alias BackOffice;

using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>What every screen must show, also when something goes wrong.</summary>
public sealed partial class BackOfficeScreenTests : IAsyncDisposable
{
    private readonly WebApplicationFactory<BackOffice::Program> _factory = BackOfficeHost.CreateSignedIn();

    [Theory]
    [InlineData("/", HttpStatusCode.OK)]
    [InlineData("/component-preview", HttpStatusCode.OK)]
    [InlineData("/no-such-page", HttpStatusCode.NotFound)]
    [InlineData("/Error", HttpStatusCode.OK)]
    [InlineData("/language?culture=xx", HttpStatusCode.BadRequest)]
    public async Task Screen_opened_statesOnceThatFundsAreSimulated(string path, HttpStatusCode expected)
    {
        var (status, html) = await OpenAsync(path, "pl");

        status.ShouldBe(expected);
        Regex.Count(html, "\u015arodki s\u0105 symulowane").ShouldBe(1);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public async Task ComponentPreview_opened_showsEveryStatusOfBothDiagrams(string language)
    {
        var (_, html) = await OpenAsync("/component-preview", language);

        // 13 states of a withdrawal, 11 of a deposit, 6 events of the sample timeline and 5 rows of the table. 18 states are different.
        var badges = Badge().Matches(html).Select(match => match.Groups[1].Value.Trim()).ToList();
        badges.Count.ShouldBe(13 + 11 + 6 + 5);
        badges.Distinct().Count().ShouldBe(18);
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private async Task<(HttpStatusCode Status, string Html)> OpenAsync(string path, string language)
    {
        await using var factory = _factory.WithWebHostBuilder(host => host.UseEnvironment("Production"));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Accept-Language", language);
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
    }

    [GeneratedRegex("<span[^>]*status-text[^>]*>([^<]*)</span>")]
    private static partial Regex Badge();
}
