using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class SignInTests(PostgresFixture postgres) : BackOfficeTest(postgres)
{
    private const string Preview = Home + "component-preview?x=1";

    [Theory]
    [InlineData(TestIdentity.AdminName, "Administrator")]
    [InlineData("olga", "Operations")]
    [InlineData("adam", "Auditor")]
    public async Task Page_openedWithoutSession_returnsAfterTheLoginAndShowsWhoSignedIn(string user, string role)
    {
        var password = user == TestIdentity.AdminName ? TestIdentity.AdminPassword : StaffPassword;

        var page = await Employee.SignInAsync(Preview, user, password);

        page.Status.ShouldBe(HttpStatusCode.OK);
        page.Address.ShouldBe(new Uri(Preview));
        page.Html.ShouldMatch($"<b[^>]*>{user}</b><small[^>]*>{role}</small>");
    }

    // A browser reads "//host" at the start of an address as another server, which could ask for the password "again".
    [Theory]
    [InlineData("/evil.example/x")]
    [InlineData("/evil.example/x?state=attention")]
    [InlineData("//evil.example")]
    [InlineData("%5Cevil.example/x")]
    [InlineData("%2Fevil.example/x")]
    public async Task Address_leadingElsewhere_staysInTheBackOfficeAfterTheLogin(string path)
    {
        var page = await Employee.SignInAsync(Home + path, "olga", StaffPassword);

        page.Address.Host.ShouldBe(new Uri(Home).Host);
        Employee.Visited.ShouldAllBe(address => address.Host.EndsWith(".test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Login_started_sendsTheBrowserToThePublicAddressWithProofKey()
    {
        using var response = await Employee.SendAsync(HttpMethod.Get, new Uri(Home));

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var address = response.Headers.Location!;
        address.GetLeftPart(UriPartial.Path).ShouldBe("https://cashbridge.test/connect/authorize");
        var query = QueryHelpers.ParseQuery(address.Query);
        query["client_id"].ToString().ShouldBe("backoffice");
        query["response_type"].ToString().ShouldBe("code");
        query["code_challenge_method"].ToString().ShouldBe("S256");
        query["redirect_uri"].ToString().ShouldBe(Home + "signin-oidc");
        query["scope"].ToString().Split(' ').ShouldBe(["openid", "admin", "offline_access"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("component-preview")]
    [InlineData("transactions")]
    [InlineData("no-such-page")]
    public async Task Address_openedWithoutSession_showsNothingBeforeTheLogin(string path)
    {
        using var response = await Employee.SendAsync(HttpMethod.Get, new Uri(Home + path));

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    // Components on a live connection can go to any page, so the connection itself needs the session.
    [Theory]
    [InlineData("_blazor/negotiate?negotiateVersion=1", "POST")]
    [InlineData("_blazor?id=1", "GET")]
    public async Task LiveConnection_withoutSession_isRefusedWithoutLogin(string path, string method)
    {
        using var response = await Employee.SendAsync(new HttpMethod(method), new Uri(Home + path));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("health/live")]
    [InlineData("health/ready")]
    [InlineData("_content/CashBridge.Ui/ui.css")]
    [InlineData("Error")]
    public async Task PublicAddress_withoutSession_opens(string path)
    {
        (await Employee.OpenAsync(Home + path)).ShouldSatisfyAllConditions(
            page => page.Status.ShouldBe(HttpStatusCode.OK),
            page => page.Address.ShouldBe(new Uri(Home + path)),
            page => page.Html.ShouldNotMatch("<script[^>]*blazor.web"));
    }

    [Fact]
    public async Task Session_started_leavesOnlyAProtectedCookieInTheBrowser()
    {
        var page = await Employee.SignInAsync(Home, "olga", StaffPassword);

        var cookie = Employee.SetCookies.Last(value => value.StartsWith("__Host-cashbridge-backoffice=", StringComparison.Ordinal)).ToLowerInvariant();
        cookie.ShouldContain("; httponly");
        cookie.ShouldContain("; secure");
        cookie.ShouldContain("; samesite=lax");
        cookie.ShouldNotContain("; expires");
        Employee.SetCookies.Where(value => value.Contains("backoffice", StringComparison.OrdinalIgnoreCase))
            .ShouldAllBe(value => value.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        var tokens = Session.Tokens;
        foreach (var token in new[] { tokens.Access, tokens.Refresh })
        {
            token.Length.ShouldBeGreaterThan(20);
            page.Html.ShouldNotContain(token);
            Employee.SetCookies.ShouldAllBe(value => !value.Contains(token, StringComparison.Ordinal));
            Employee.Visited.ShouldAllBe(address => !address.Query.Contains(token, StringComparison.Ordinal));
            Logs.Messages.ShouldAllBe(message => !message.Contains(token, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Employee_signedOut_mustSignInAgainEverywhere()
    {
        var page = await Employee.SignInAsync(Home, "olga", StaffPassword);
        using var copied = NewBrowser();
        copied.Cookies.Add(Employee.Cookies.GetAllCookies());

        var end = await Employee.SubmitAsync(page);

        end.Address.AbsolutePath.ShouldBe("/login");
        Employee.Visited.ShouldContain(address => address.AbsolutePath == "/connect/logout" && address.Host == "cashbridge.test");
        Employee.Visited.ShouldAllBe(address => !address.Query.Contains("id_token_hint", StringComparison.Ordinal));
        // Whoever copied the cookie before has nothing.
        using var response = await copied.SendAsync(HttpMethod.Get, new Uri(Home));
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    // The browser ends the session of the API by itself. The tokens kept here must not wait for that.
    [Fact]
    public async Task SignOut_withoutTheApi_stillRemovesTheSessionAndItsTokens()
    {
        var page = await Employee.SignInAsync(Home, "olga", StaffPassword);
        Employee.UnreachablePath = "/connect/logout";

        var end = await Employee.SubmitAsync(page);

        end.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        Sessions.ShouldBeEmpty();
    }

    [Fact]
    public async Task SignOut_sentByAForeignPage_isRefused()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);

        using (var post = await Employee.SendAsync(HttpMethod.Post, new Uri(Home + "logout"), new FormUrlEncodedContent([])))
        {
            post.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using var page = await Employee.SendAsync(HttpMethod.Get, new Uri(Home + "component-preview"));
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Login_answeredWithARefusal_showsTheErrorPageOnce()
    {
        var page = await Employee.OpenAsync(Home + "signin-oidc?error=access_denied&state=forged");

        page.Address.ShouldBe(new Uri(Home + "Error"));
        page.Html.ShouldContain("Something went wrong");
    }

    [Theory]
    [InlineData("CashBridge:BaseAddress", null)]
    [InlineData("CashBridge:BaseAddress", "http://api.internal")]
    [InlineData("CashBridge:PublicAddress", "cashbridge")]
    [InlineData("CashBridge:ClientSecret", " ")]
    public async Task Setting_missingOrUnsafe_stopsTheStartAndIsNamed(string name, string? value)
    {
        await using var host = Staff.WithWebHostBuilder(builder => builder.UseSetting(name, value));

        Should.Throw<InvalidOperationException>(() => host.Services).Message.ShouldContain(name);
    }

}
