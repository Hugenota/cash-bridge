extern alias BackOffice;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>The applications speak only English. The browser remembers its theme, but has no say in the language.</summary>
public sealed class BackOfficeLanguageTests : IAsyncDisposable
{
    private const string ThemeCookie = "CashBridge.Theme";

    private readonly WebApplicationFactory<BackOffice::Program> _factory = BackOfficeHost.CreateSignedIn();

    // The cookie is from the time when there was a choice of the language.
    [Theory]
    [InlineData("Accept-Language", "pl-PL,pl;q=0.9")]
    [InlineData("Accept-Language", "de-DE")]
    [InlineData("Cookie", ".AspNetCore.Culture=c%3Dpl%7Cuic%3Dpl")]
    public async Task Page_openedInBrowserWithAnotherLanguage_isInEnglish(string header, string value)
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add(header, value);

        var html = WebUtility.HtmlDecode(await GetPageAsync(client, "/component-preview?ui-culture=pl&culture=pl"));

        html.ShouldContain("<html lang=\"en\"");
        html.ShouldContain("Needs investigation");
        html.ShouldContain("1,234,567.89");
        html.ShouldContain("2 Jan 2026<span>, </span></span>12:00:00 UTC");
    }

    [Fact]
    public async Task Language_chosenByOldLink_isNotFound()
    {
        using var client = CreateClient();

        using var response = await client.GetAsync(
            new Uri("/language?culture=pl&returnUrl=/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("material-dark", "material-dark-base.css")]
    [InlineData("../../evil", "material-base.css")]
    public async Task ThemeCookie_pageOpened_isUsedInFirstResponse(string cookie, string expected)
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{ThemeCookie}={cookie}");

        var html = await GetPageAsync(client, "/transactions");

        html.ShouldContain(expected);
        html.ShouldNotContain("evil");
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private HttpClient CreateClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = _factory.ClientOptions.BaseAddress });

    private static Task<string> GetPageAsync(HttpClient client, string path) =>
        client.GetStringAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
}
