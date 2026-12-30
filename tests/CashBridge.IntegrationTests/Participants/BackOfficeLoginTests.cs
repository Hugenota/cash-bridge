using System.Net;
using System.Text;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

public sealed class BackOfficeLoginTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Theory]
    [InlineData("admin", "Admin")]
    [InlineData("olga", "Operations")]
    [InlineData("adam", "Auditor")]
    public async Task User_signsIn_getsTokensWithTheirRole(string user, string role)
    {
        await using var host = Host();
        using var browser = Browser(host);

        var tokens = await new BackOfficeSession(browser).SignInAsync(user, Password(user));

        var identity = JsonSerializer.Deserialize<JsonElement>(
            Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(tokens.GetProperty("id_token").GetString()!.Split('.')[1])));
        identity.GetProperty("name").GetString().ShouldBe(user);
        identity.GetProperty("role").GetString().ShouldBe(role);
        identity.GetProperty("nonce").GetString().ShouldBe("the-nonce");
        identity.GetProperty("aud").GetString().ShouldBe(TestIdentity.BackOfficeClientId);
        using var list = await SendAsync(browser, HttpMethod.Get, "/admin/participants", tokens.GetProperty("access_token").GetString());
        list.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("id_token")]
    [InlineData("refresh_token")]
    public async Task TokenOfAnotherKind_usedAsAccessToken_isRefused(string kind)
    {
        using var browser = Browser(Api);
        var tokens = await new BackOfficeSession(browser).SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        using var response = await SendAsync(browser, HttpMethod.Get, "/admin/participants", tokens.GetProperty(kind).GetString());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("redirect_uri", "https://evil.test/signin-oidc")]
    [InlineData("redirect_uri", BackOfficeSession.RedirectUri + "/more")]
    [InlineData("client_id", "nobody")]
    [InlineData("client_id", TestIdentity.BankClientId)]
    public async Task ForeignRedirectAddressOrClient_requested_neverLeavesThePlatform(string parameter, string value)
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var parameters = session.AuthorizeParameters();
        parameters[parameter] = value;

        using var response = await session.AuthorizeAsync(parameters);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Headers.Location.ShouldBeNull();
    }

    [Theory]
    [InlineData("code_challenge", null)]
    [InlineData("code_challenge_method", "plain")]
    [InlineData("code_challenge_method", null)]
    [InlineData("scope", "openid partner.transactions")]
    [InlineData("response_type", "token")]
    public async Task RequestWithoutRequiredProtection_sent_getsNoCode(string parameter, string? value)
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var parameters = session.AuthorizeParameters();
        if (value is null)
        {
            parameters.Remove(parameter);
        }
        else
        {
            parameters[parameter] = value;
        }

        using var response = await session.AuthorizeAsync(parameters);

        // OpenIddict reports the mistake to the registered address, and never opens the login page.
        (response.Headers.Location?.OriginalString ?? "").ShouldNotContain("/login");
        (response.Headers.Location?.OriginalString ?? "").ShouldNotContain("code=");
    }

    [Fact]
    public async Task Code_exchangedWithOtherVerifier_isRefused()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var code = await session.CodeAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        using var response = await session.ExchangeAsync(code, new string('a', 43));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Code_exchangedTwice_isRefusedAndRevokesTheTokens()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var code = await session.CodeAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        using var first = await session.ExchangeAsync(code);
        var token = (await JsonAsync(first)).GetProperty("access_token").GetString();

        using var second = await session.ExchangeAsync(code);

        second.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var revoked = await SendAsync(browser, HttpMethod.Get, "/admin/participants", token);
        revoked.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RoleChangedInConfiguration_restarted_oldTokensStopWorking()
    {
        JsonElement tokens;
        await using (var before = Host())
        {
            using var browser = Browser(before);
            tokens = await new BackOfficeSession(browser).SignInAsync("olga", StaffPassword);
        }

        var settings = Extras();
        settings["Identity:Users:olga:Role"] = "Auditor";
        await using var after = Host(settings);
        using var browserAfter = Browser(after);

        using var list = await SendAsync(browserAfter, HttpMethod.Get, "/admin/participants", tokens.GetProperty("access_token").GetString());
        list.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var refresh = await new BackOfficeSession(browserAfter).RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
        refresh.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RefreshToken_used_givesNewAccessToken()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        Api.Clock.Advance(TimeSpan.FromMinutes(30));

        using var response = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var list = await SendAsync(
            browser, HttpMethod.Get, "/admin/participants", (await JsonAsync(response)).GetProperty("access_token").GetString());
        list.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WrongPasswordAndUnknownUser_refused_lookTheSame()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);

        using var wrongPassword = await session.LogInAsync(TestIdentity.AdminName, "wrong");
        using var unknownUser = await session.LogInAsync("nobody", "wrong");

        wrongPassword.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = WithoutToken(await wrongPassword.Content.ReadAsStringAsync(CancellationToken));
        body.ShouldContain("The user name or the password is not correct");
        WithoutToken(await unknownUser.Content.ReadAsStringAsync(CancellationToken)).ShouldBe(body);
    }

    [Theory]
    [InlineData("https://evil.test/")]
    [InlineData("//evil.test/")]
    [InlineData("/admin/participants")]
    [InlineData("")]
    public async Task ReturnAddressOutsideLogin_requested_isRefused(string returnUrl)
    {
        using var browser = Browser(Api);

        using var response = await browser.GetAsync(
            new Uri($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}", UriKind.Relative), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LoginForm_sentWithoutAntiforgeryToken_isRefused()
    {
        using var browser = Browser(Api);
        using var challenge = await new BackOfficeSession(browser).AuthorizeAsync();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user"] = TestIdentity.AdminName,
            ["password"] = TestIdentity.AdminPassword,
        });

        using var response = await browser.PostAsync(new Uri(challenge.Headers.Location!.PathAndQuery(), UriKind.Relative), form, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
    }

    [Fact]
    public async Task LoginPage_opened_cannotBeFramedCachedOrScripted()
    {
        using var browser = Browser(Api);
        using var challenge = await new BackOfficeSession(browser).AuthorizeAsync();

        using var page = await browser.GetAsync(new Uri(challenge.Headers.Location!.PathAndQuery(), UriKind.Relative), CancellationToken);

        var policy = page.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("default-src 'none'");
        policy.ShouldContain("frame-ancestors 'none'");
        page.Headers.CacheControl!.NoStore.ShouldBeTrue();
        page.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
    }

    [Fact]
    public async Task SessionCookie_issuedOutsideDevelopment_isProtected()
    {
        await using var original = Api.WithWebHostBuilder(host => host.UseSetting("environment", "Production"));
        using var browser = original.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://cashbridge.test") });

        using var login = await new BackOfficeSession(browser).LogInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-cashbridge-login=", StringComparison.Ordinal));
        cookie.ShouldContain("secure");
        cookie.ShouldContain("httponly");
        cookie.ShouldContain("samesite=lax");
    }

    [Fact]
    public async Task Logout_requested_endsTheSessionAndReturnsToTheBackOffice()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        var address = QueryHelpers.AddQueryString("/connect/logout", new Dictionary<string, string?>
        {
            ["id_token_hint"] = tokens.GetProperty("id_token").GetString(),
            ["post_logout_redirect_uri"] = TestIdentity.BackOfficeAddress + "signout-callback-oidc",
        });

        using var logout = await browser.GetAsync(new Uri(address, UriKind.Relative), CancellationToken);
        using var next = await session.AuthorizeAsync();

        logout.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        logout.Headers.Location!.GetLeftPart(UriPartial.Path).ShouldBe(TestIdentity.BackOfficeAddress + "signout-callback-oidc");
        next.Headers.Location!.OriginalString.ShouldContain("/login");
    }

    /// <summary>The cookie may be gone, or belong to a later session. The BackOffice still says which session it means.</summary>
    [Fact]
    public async Task Logout_withoutTheCookie_endsTheSessionOfTheBackOffice()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        using var otherBrowser = Browser(Api);
        var other = await new BackOfficeSession(otherBrowser).SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        using var withoutCookie = Browser(Api);
        // The BackOffice keeps the first id_token for hours.
        Api.Clock.Advance(TimeSpan.FromHours(2));

        using var logout = await withoutCookie.GetAsync(
            new Uri("/connect/logout?id_token_hint=" + tokens.GetProperty("id_token").GetString(), UriKind.Relative), CancellationToken);

        logout.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var refresh = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
        refresh.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var otherRefresh = await new BackOfficeSession(otherBrowser).RefreshAsync(other.GetProperty("refresh_token").GetString()!);
        otherRefresh.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>The new cookie replaces the old one, so nothing could end the earlier session any more.</summary>
    [Fact]
    public async Task SecondSignIn_inTheSameBrowser_endsTheFirstSession()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        var path = "/login?returnUrl=" + Uri.EscapeDataString("/connect/authorize?x=1");

        using (var wrong = await session.SubmitAsync(path, TestIdentity.AdminName, "wrong"))
        {
            using var still = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());
            still.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var second = await session.SubmitAsync(path, TestIdentity.AdminName, TestIdentity.AdminPassword);

        second.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var me = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());
        me.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var next = await session.AuthorizeAsync();
        next.Headers.Location!.GetLeftPart(UriPartial.Path).ShouldBe(BackOfficeSession.RedirectUri);
    }

    /// <summary>Somebody may have copied the cookie and the tokens before. The end of the session is the end of the copies too.</summary>
    [Fact]
    public async Task Logout_requested_endsCopiesOfTheCookieAndTheTokens()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        using var login = await session.LogInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("cashbridge-login=", StringComparison.Ordinal)).Split(';')[0];
        var first = await session.SignInAgainAsync();
        var second = await session.SignInAgainAsync();
        // The same employee at another computer.
        using var otherBrowser = Browser(Api);
        var other = await new BackOfficeSession(otherBrowser).SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        using var logout = await browser.GetAsync(new Uri("/connect/logout", UriKind.Relative), CancellationToken);

        logout.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        foreach (var tokens in new[] { first, second })
        {
            using var list = await SendAsync(browser, HttpMethod.Get, "/admin/participants", tokens.GetProperty("access_token").GetString());
            list.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            using var refresh = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
            refresh.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using var thief = Api.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
        thief.DefaultRequestHeaders.Add("Cookie", cookie);
        using var authorize = await new BackOfficeSession(thief).AuthorizeAsync();
        authorize.Headers.Location!.OriginalString.ShouldContain("/login");

        using var otherList = await SendAsync(otherBrowser, HttpMethod.Get, "/admin/participants", other.GetProperty("access_token").GetString());
        otherList.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var otherRefresh = await new BackOfficeSession(otherBrowser).RefreshAsync(other.GetProperty("refresh_token").GetString()!);
        otherRefresh.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("admin", "Admin")]
    [InlineData("olga", "Operations")]
    [InlineData("adam", "Auditor")]
    public async Task Employee_asksWhoTheyAre_getsNameAndRole(string user, string role)
    {
        await using var host = Host();
        using var browser = Browser(host);
        var tokens = await new BackOfficeSession(browser).SignInAsync(user, Password(user));

        using var response = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var me = await JsonAsync(response);
        me.GetProperty("name").GetString().ShouldBe(user);
        me.GetProperty("role").GetString().ShouldBe(role);
    }

    /// <summary>The token still has the old role.</summary>
    [Theory]
    [InlineData("UPDATE participants.user_roles SET role_id = (SELECT id FROM participants.roles WHERE name = 'Auditor') WHERE user_id = (SELECT id FROM participants.users WHERE user_name = 'olga')", "Auditor")]
    [InlineData("DELETE FROM participants.user_roles WHERE user_id = (SELECT id FROM participants.users WHERE user_name = 'olga')", null)]
    [InlineData("DELETE FROM participants.users WHERE user_name = 'olga'", null)]
    public async Task Employee_changedInTheDatabase_isSeenAtOnce(string sql, string? role)
    {
        await using var host = Host();
        using var browser = Browser(host);
        var tokens = await new BackOfficeSession(browser).SignInAsync("olga", StaffPassword);
        await using (var connection = await Postgres.OpenConnectionAsync(CancellationToken))
        {
#pragma warning disable CA2100 // The text comes from the test data above.
            await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            (await command.ExecuteNonQueryAsync(CancellationToken)).ShouldBe(1);
        }

        using var response = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());

        response.StatusCode.ShouldBe(role is null ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        if (role is not null)
        {
            (await JsonAsync(response)).GetProperty("role").GetString().ShouldBe(role);
        }
    }

    [Fact]
    public async Task Partner_asksWhoTheyAre_isRefused()
    {
        var token = await TokenAsync(Client, TestIdentity.BankClientId, TestIdentity.BankSecret);

        using var response = await SendAsync(Client, HttpMethod.Get, "/admin/me", token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>In a container the BackOffice reaches the API at another address than the browser does.</summary>
    [Fact]
    public async Task ApiReachedAtInternalAddress_keepsItsIssuerAndItsTokens()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var code = await session.CodeAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);
        using var inside = Api.CreateClient(new() { BaseAddress = new Uri("http://api:8080") });
        using var here = await browser.GetAsync(new Uri("/.well-known/openid-configuration", UriKind.Relative), CancellationToken);
        var issuer = (await JsonAsync(here)).GetProperty("issuer").GetString();

        using var there = await inside.GetAsync(new Uri("/.well-known/openid-configuration", UriKind.Relative), CancellationToken);
        var metadata = await JsonAsync(there);
        using var exchange = await session.ExchangeAsync(code, through: inside);
        var tokens = await JsonAsync(exchange);

        metadata.GetProperty("issuer").GetString().ShouldBe(issuer);
        metadata.GetProperty("token_endpoint").GetString().ShouldBe("http://api:8080/connect/token");
        metadata.GetProperty("authorization_endpoint").GetString().ShouldBe("http://api:8080/connect/authorize");
        using var me = await SendAsync(inside, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var meOutside = await SendAsync(browser, HttpMethod.Get, "/admin/me", tokens.GetProperty("access_token").GetString());
        meOutside.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>So a server that ends TLS in front of the API has to say that the browser used https.</summary>
    [Fact]
    public async Task ApiReachedWithoutHttps_outsideDevelopment_isRefused()
    {
        await using var original = Api.WithWebHostBuilder(host => host.UseSetting("environment", "Production"));
        using var inside = original.CreateClient(new() { BaseAddress = new Uri("http://api:8080") });

        using var response = await inside.GetAsync(new Uri("/.well-known/openid-configuration", UriKind.Relative), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static string Password(string user) => user == TestIdentity.AdminName ? TestIdentity.AdminPassword : StaffPassword;

    private static string WithoutToken(string page) =>
        string.Join('\n', page.Split('\n').Where(line => !line.Contains("__RequestVerificationToken", StringComparison.Ordinal)));
}
