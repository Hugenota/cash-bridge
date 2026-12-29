extern alias BackOffice;

using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests;

public sealed class BackOfficePageTests
{
    [Fact]
    public async Task HomePage_opened_statesThatFundsAreSimulated()
    {
        await using var factory = new WebApplicationFactory<BackOffice::Program>();
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        html.ShouldContain("Simulated funds only");
    }
}
