extern alias BackOffice;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class BackOfficeLanguageTests : IAsyncDisposable
{
    private readonly WebApplicationFactory<BackOffice::Program> _factory = BackOfficeHost.CreateSignedIn();

    [Theory]
    [InlineData("pl-PL,pl;q=0.9", "<html lang=\"pl\"")]
    [InlineData("en-US", "<html lang=\"en\"")]
    [InlineData("de-DE", "<html lang=\"en\"")]
    public async Task FirstVisit_opened_usesBrowserLanguageOrEnglish(string acceptLanguage, string expected)
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Accept-Language", acceptLanguage);

        (await GetPageAsync(client, "/transactions")).ShouldContain(expected);
    }

    [Fact]
    public async Task ChosenLanguage_nextPageOpened_overridesBrowserLanguage()
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Accept-Language", "en");

        using var response = await SwitchAsync(client, "pl", "/component-preview?x=1");

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.ShouldBe("/component-preview?x=1");
        (await GetPageAsync(client, "/transactions")).ShouldContain("<html lang=\"pl\"");
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("")]
    [InlineData("/\u0142")]
    public async Task ForeignReturnUrl_languageSwitched_redirectsHome(string returnUrl)
    {
        using var client = CreateClient();

        using var response = await SwitchAsync(client, "pl", returnUrl);

        response.Headers.Location!.OriginalString.ShouldBe("/");
    }

    [Fact]
    public async Task UnsupportedLanguage_switched_isRejectedWithoutCookie()
    {
        using var client = CreateClient();

        using var response = await SwitchAsync(client, "de", "/");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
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

    [Theory]
    [InlineData("en", "Needs investigation", "Awaiting cash")]
    [InlineData("pl", "Wymaga wyja\u015bnienia", "Oczekuje na got\u00f3wk\u0119")]
    public async Task ComponentPreview_opened_showsStatusesOfBothOperations(string language, string withdrawal, string deposit)
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Accept-Language", language);

        var html = WebUtility.HtmlDecode(await GetPageAsync(client, "/component-preview"));

        html.ShouldContain(withdrawal);
        html.ShouldContain(deposit);
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private const string ThemeCookie = "CashBridge.Theme";

    private HttpClient CreateClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = _factory.ClientOptions.BaseAddress });

    private static Task<string> GetPageAsync(HttpClient client, string path) =>
        client.GetStringAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

    private static Task<HttpResponseMessage> SwitchAsync(HttpClient client, string culture, string returnUrl) =>
        client.GetAsync(
            new Uri($"/language?culture={culture}&returnUrl={Uri.EscapeDataString(returnUrl)}", UriKind.Relative),
            TestContext.Current.CancellationToken);
}
