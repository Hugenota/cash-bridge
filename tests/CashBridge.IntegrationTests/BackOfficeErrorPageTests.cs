extern alias BackOffice;

using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests;

public sealed class BackOfficeErrorPageTests
{
    [Theory]
    [InlineData("/no-such-page", "<title>Page not found \u00b7 CashBridge BackOffice</title>")]
    [InlineData("/Error", "<title>Something went wrong \u00b7 CashBridge BackOffice</title>")]
    public async Task ErrorPage_opened_namesApplicationAndOffersWayOut(string path, string title)
    {
        await using var factory = new WebApplicationFactory<BackOffice::Program>();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        var html = System.Net.WebUtility.HtmlDecode(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        html.ShouldContain(title);
        html.ShouldMatch("<a[^>]* href=\"/\"[^>]*>Back to home page</a>");
    }
}
