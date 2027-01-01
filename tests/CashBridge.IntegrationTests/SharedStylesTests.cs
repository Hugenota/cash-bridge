extern alias BackOffice;

using System.Net;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.BackOffice;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests;

/// <summary>The styles are plain files, so a wrong address would be visible only in a browser.</summary>
public sealed partial class SharedStylesTests : IAsyncDisposable
{
    private readonly WebApplicationFactory<BackOffice::Program> _factory = BackOfficeHost.CreateSignedIn();

    [Theory]
    [InlineData("material", "tokens-light")]
    [InlineData("material-dark", "tokens-dark")]
    public async Task Theme_remembered_hasItsOwnColorsAfterTheContrastStyles(string theme, string expected)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"CashBridge.Theme={theme}");

        var styles = Stylesheet().Matches(await GetAsync(client, "/")).Select(match => match.Groups[1].Value).ToList();

        var contrast = styles.FindIndex(style => style.Contains($"{theme}-wcag.css", StringComparison.Ordinal));
        styles[contrast + 1].ShouldContain(expected);
        (await GetAsync(client, "/" + styles[contrast + 1])).ShouldContain("--rz-primary:");
    }

    // The theme can change at any time, so a value missing in one of the files would come from the other theme.
    [Fact]
    public async Task LightAndDarkColors_compared_setTheSameVariables()
    {
        using var client = _factory.CreateClient();

        var light = VariablesOf(await GetAsync(client, "/_content/CashBridge.Ui/tokens-light.css"));

        light.ShouldNotBeEmpty();
        VariablesOf(await GetAsync(client, "/_content/CashBridge.Ui/tokens-dark.css")).ShouldBe(light);
    }

    [Fact]
    public async Task Font_inSharedStyles_isServedByTheApplication()
    {
        using var client = _factory.CreateClient();
        var styles = await GetAsync(client, "/_content/CashBridge.Ui/ui.css");
        var address = new Uri(new Uri(client.BaseAddress!, "/_content/CashBridge.Ui/ui.css"), FontAddress().Match(styles).Groups[1].Value);

        using var response = await client.GetAsync(address, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("font/woff2");
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private static async Task<string> GetAsync(HttpClient client, string path) =>
        await client.GetStringAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

    private static List<string> VariablesOf(string styles) => [.. Variable().Matches(styles).Select(match => match.Value)];

    [GeneratedRegex("<link rel=\"stylesheet\" href=\"([^\"]+)\"")]
    private static partial Regex Stylesheet();

    [GeneratedRegex("--[a-z-]+(?=:)")]
    private static partial Regex Variable();

    [GeneratedRegex("url\\(\"([^\"]+Inter[^\"]+)\"\\)")]
    private static partial Regex FontAddress();
}
