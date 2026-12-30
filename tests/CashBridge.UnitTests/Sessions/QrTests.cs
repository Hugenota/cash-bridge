using CashBridge.Sessions;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.Sessions;

public sealed class QrTests
{
    [Fact]
    public void Token_created_has256RandomBitsSafeInAnAddress()
    {
        var tokens = Enumerable.Range(0, 1000).Select(_ => QrToken.Create()).ToList();

        tokens.Distinct().Count().ShouldBe(1000);
        tokens.ShouldAllBe(token => token.Length == 43 && token.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
    }

    [Theory]
    [InlineData("https://cashbridge.test/s#", false, true)]
    [InlineData("https://cashbridge.test:8443/s#", false, true)]
    [InlineData("http://localhost:5100/s#", true, true)]
    [InlineData("http://localhost:5100/s#", false, false)]
    [InlineData("https://cashbridge.test/s/", false, false)]
    [InlineData("https://cashbridge.test/s", false, false)]
    [InlineData("https://cashbridge.test/x/s#", false, false)]
    [InlineData("https://user@cashbridge.test/s#", false, false)]
    [InlineData("ftp://cashbridge.test/s#", true, false)]
    [InlineData("/s#", true, false)]
    [InlineData("", true, false)]
    public void QrPrefix_configured_mustBeASafeAddress(string prefix, bool isDevelopment, bool expected) =>
        new SessionsOptions { QrPrefix = prefix }.IsValid(isDevelopment).ShouldBe(expected);

    [Fact]
    public void OpenedSession_writtenToALog_doesNotRevealTheToken() =>
        new OpenedSession(SessionId.New(), "https://cashbridge.test/s#secret", DateTimeOffset.UnixEpoch).ToString()!
            .ShouldNotContain("secret");
}
