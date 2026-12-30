using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

/// <summary>After signing out nothing from the session may work, whatever else was happening at that moment.</summary>
public sealed class SignOutAcceptanceTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Fact]
    public async Task Logout_requestedWhileTokensAreRefreshed_leavesNoWorkingToken()
    {
        for (var round = 0; round < 12; round++)
        {
            // A new host, because one address may send only thirty forms in a minute.
            await using var host = Host();
            using var browser = Browser(host);
            var session = new BackOfficeSession(browser);
            var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
            var refresh = tokens.GetProperty("refresh_token").GetString()!;

            // The first request of a host is slow, so it must not be the measured one.
            using var warm = await session.RefreshAsync(refresh);
            refresh = (await JsonAsync(warm)).GetProperty("refresh_token").GetString()!;
            var refreshing = Task.Run(() => session.RefreshAsync(refresh), CancellationToken);
            await Task.Delay(round, CancellationToken);
            using var logout = await browser.GetAsync(new Uri("/connect/logout", UriKind.Relative), CancellationToken);
            using var refreshed = await refreshing;

            logout.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            if (refreshed.StatusCode == HttpStatusCode.OK)
            {
                var copy = await JsonAsync(refreshed);
                using var again = await session.RefreshAsync(copy.GetProperty("refresh_token").GetString()!);
                again.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"refresh token, round {round}");
                using var list = await SendAsync(browser, HttpMethod.Get, "/admin/me", copy.GetProperty("access_token").GetString());
                list.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"access token, round {round}");
            }
        }
    }

    /// <summary>The same moment without luck: a token saved just after the others were revoked.</summary>
    [Fact]
    public async Task TokenSavedAfterLogout_used_isRefused()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        using var logout = await browser.GetAsync(new Uri("/connect/logout", UriKind.Relative), CancellationToken);
        await using (var connection = await Postgres.OpenConnectionAsync(CancellationToken))
        {
            await using var command = new NpgsqlCommand("UPDATE participants.oauth_tokens SET status = 'valid' WHERE status = 'revoked'", connection);
            (await command.ExecuteNonQueryAsync(CancellationToken)).ShouldBeGreaterThan(0);
        }

        using var me = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());
        using var refresh = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);

        me.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        refresh.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CodeIssuedBeforeLogout_exchangedAfterIt_isRefused()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var code = await session.CodeAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        using var logout = await browser.GetAsync(new Uri("/connect/logout", UriKind.Relative), CancellationToken);
        using var exchange = await session.ExchangeAsync(code);

        exchange.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zażółć \ud83d\ude00")]
    public async Task StrangeName_typed_getsTheUsualAnswer(string name)
    {
        using var browser = Browser(Api);

        using var response = await new BackOfficeSession(browser).LogInAsync(name, "wrong");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("The user name or the password is not correct");
    }
}
