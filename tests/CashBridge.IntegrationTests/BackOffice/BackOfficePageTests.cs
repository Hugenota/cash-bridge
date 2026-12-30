
namespace CashBridge.IntegrationTests.BackOffice;

public sealed class BackOfficePageTests
{
    [Fact]
    public async Task HomePage_opened_statesThatFundsAreSimulated()
    {
        await using var factory = BackOfficeHost.CreateSignedIn();
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        html.ShouldContain("Funds are simulated");
    }

    // The first live screen has the address the page was loaded with, so a link clicked before it must load the whole page.
    [Fact]
    public async Task Link_clickedBeforeThePageIsLive_loadsTheWholePage()
    {
        await using var factory = BackOfficeHost.CreateSignedIn();
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        html.ShouldContain("<body data-enhance-nav=\"false\">");
    }
}
