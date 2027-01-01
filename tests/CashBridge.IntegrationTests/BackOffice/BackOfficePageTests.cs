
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
}
