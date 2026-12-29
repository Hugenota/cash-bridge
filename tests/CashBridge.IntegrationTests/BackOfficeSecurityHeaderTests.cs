extern alias BackOffice;

using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests;

public sealed partial class BackOfficeSecurityHeaderTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/no-such-page")]
    public async Task Page_opened_allowsOnlyOwnScripts(string path)
    {
        await using var original = new WebApplicationFactory<BackOffice::Program>();
        await using var factory = original.WithWebHostBuilder(host => host.UseEnvironment("Production"));
        using var client = factory.CreateClient();

        var first = await OpenAsync(client, path);
        var second = await OpenAsync(client, path);

        first.ScriptSource.ShouldBe($"script-src 'self' 'nonce-{first.PageNonce}'");
        first.PageNonce.ShouldNotBe(second.PageNonce);
    }

    private static async Task<(string ScriptSource, string PageNonce)> OpenAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var policy = string.Join("; ", response.Headers.GetValues("Content-Security-Policy"));

        return (policy.Split("; ").Single(directive => directive.StartsWith("script-src", StringComparison.Ordinal)),
            System.Net.WebUtility.HtmlDecode(ImportMapNonce().Match(html).Groups[1].Value));
    }

    [GeneratedRegex("<script type=\"importmap\"[^>]* nonce=\"([^\"]+)\"")]
    private static partial Regex ImportMapNonce();
}
