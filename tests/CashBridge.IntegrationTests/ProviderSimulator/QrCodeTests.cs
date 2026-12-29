extern alias ProviderSimulator;

using ProviderSimulator::CashBridge.Simulators.Provider.Customers;

namespace CashBridge.IntegrationTests.ProviderSimulator;

public sealed class QrCodeTests
{
    private const string Prefix = "https://cashbridge.test/s#";
    private const string Token = "AZaz09-_AZaz09-_AZaz09-_AZaz09-_AZaz09-_AZa";

    [Fact]
    public void ConfiguredAddress_read_returnsTheToken() => QrCode.ReadToken(Prefix + Token, Prefix).ShouldBe(Token);

    [Theory]
    [InlineData("")]
    [InlineData("tttttttttttttttttttttttttttttttttttttttttttt")]
    [InlineData("http://cashbridge.test/s#{token}")]
    [InlineData("https://cashbridge.test.evil.example/s#{token}")]
    [InlineData("https://evil.example/s#{token}")]
    [InlineData("https://cashbridge.test/s/more#{token}")]
    [InlineData("https://cashbridge.test/s?x=1#{token}")]
    [InlineData("https://cashbridge.test/s#{token}t")]
    [InlineData("https://cashbridge.test/s#{token}\n")]
    [InlineData("https://cashbridge.test/s#short")]
    public void OtherText_read_returnsNull(string text) =>
        QrCode.ReadToken(text.Replace("{token}", Token, StringComparison.Ordinal), Prefix).ShouldBeNull();
}
