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

    [Fact]
    public async Task FiveWrongPasswords_sentTogether_lockTheAccountForFifteenMinutes()
    {
        await using var host = Host();
        using var browser = Browser(host);
        var session = new BackOfficeSession(browser);
        // Each attempt has its own cookies. In a shared jar they replace each other's form token, and a refused form is not an attempt.
        await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var attacker = Browser(host);
            using var refused = await new BackOfficeSession(attacker).LogInAsync("olga", "wrong");
            refused.StatusCode.ShouldBe(HttpStatusCode.OK);
        }));

        using var locked = await session.LogInAsync("olga", StaffPassword);
        using var otherBrowser = Browser(host);
        using var otherUser = await new BackOfficeSession(otherBrowser).LogInAsync("adam", StaffPassword);
        // ASP.NET Core Identity uses the system clock for the lock, so the test moves its end instead.
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var shorten = new NpgsqlCommand(
            """
            UPDATE participants.users SET lockout_end = lockout_end - interval '15 minutes'
            WHERE lockout_end > now() + interval '14 minutes'
            """, connection);
        (await shorten.ExecuteNonQueryAsync(CancellationToken)).ShouldBe(1);
        using var later = await session.LogInAsync("olga", StaffPassword);

        // A locked account answers exactly as a wrong password does.
        locked.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await locked.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("The user name or the password is not correct");
        otherUser.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        later.StatusCode.ShouldBe(HttpStatusCode.Redirect);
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

    private static string Password(string user) => user == TestIdentity.AdminName ? TestIdentity.AdminPassword : StaffPassword;

    private static string WithoutToken(string page) =>
        string.Join('\n', page.Split('\n').Where(line => !line.Contains("__RequestVerificationToken", StringComparison.Ordinal)));
}
