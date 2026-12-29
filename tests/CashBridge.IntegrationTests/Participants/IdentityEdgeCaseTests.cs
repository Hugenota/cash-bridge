using System.Net;
using System.Text;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

/// <summary>Requests that no correct client sends, and what remains of a session when it should be over.</summary>
public sealed class IdentityEdgeCaseTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    private const string LoginPath = "/login?returnUrl=%2Fconnect%2Fauthorize%3Fclient_id%3Dbackoffice";

    public static TheoryData<string, string> UnreadableForms() => new()
    {
        { "/connect/token", "grant_type=client_credentials&client_id=demo%00bank" },
        { "/connect/token", TooManyFields() },
        { "/connect/token", new string('k', 3000) + "=1" },
        { LoginPath, "user=ad%00min&password=x" },
        { LoginPath, TooManyFields() },
        { "/connect/authorize", "client_id=back%00office" },
    };

    [Theory]
    [MemberData(nameof(UnreadableForms))]
    public async Task FormThatCannotBeRead_sent_isMistakeOfTheClient(string path, string form)
    {
        using var browser = Browser(Api);
        using var content = new StringContent(form, Encoding.ASCII, "application/x-www-form-urlencoded");

        using var response = await browser.PostAsync(new Uri(path, UriKind.Relative), content, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // The form is read for every address, so a broken one must not look like an error of the platform anywhere.
    [Theory]
    [InlineData("/connect/token", "multipart/form-data; boundary=x", "--x\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nabc")]
    [InlineData("/health/live", "multipart/form-data; boundary=x", "--x\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nabc")]
    [InlineData("/connect/token", "application/x-www-form-urlencoded; charset=utf-7", "grant_type=client_credentials")]
    public async Task FormCutOffOrInRefusedEncoding_sent_isMistakeOfTheClient(string path, string contentType, string form)
    {
        using var browser = Browser(Api);
        using var content = new ByteArrayContent(Encoding.ASCII.GetBytes(form));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        using var response = await browser.PostAsync(new Uri(path, UriKind.Relative), content, CancellationToken);

        ((int)response.StatusCode).ShouldBeInRange(400, 499);
    }

    [Theory]
    [InlineData("client_id")]
    [InlineData("redirect_uri")]
    public async Task AuthorizationWithNullCharacter_requested_isMistakeOfTheClient(string parameter)
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var parameters = session.AuthorizeParameters();
        parameters[parameter] += "\0";

        using var response = await session.AuthorizeAsync(parameters);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // Kestrel refuses to send a header with such characters, so a correct password would end with an error 500.
    [Theory]
    [InlineData("/connect/authorize?state=%C5%BC")]
    [InlineData("/connect/authorize?state=a%0D%0AX-Injected%3A%20b")]
    [InlineData("/connect/authorize?state=%01")]
    public async Task ReturnAddressThatCannotBeHeader_afterCorrectPassword_isRefusedOrEncoded(string returnUrl)
    {
        using var browser = Browser(Api);
        // The query parameter is decoded once, so the address itself contains the character.
        var path = "/login?returnUrl=" + returnUrl.Replace("?", "%3F", StringComparison.Ordinal);
        using var page = await browser.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
        if (page.StatusCode == HttpStatusCode.BadRequest)
        {
            return;
        }

        using var response = await new BackOfficeSession(browser).SubmitAsync(path, TestIdentity.AdminName, TestIdentity.AdminPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        // Read as sent: the typed header would encode the address on its own.
        response.Headers.NonValidated["Location"].Single().ShouldAllBe(character => character > ' ' && character < 127);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccessToken_sentOutsideTheHeader_isNotAccepted(bool inQuery)
    {
        using var browser = Browser(Api);
        var token = (await new BackOfficeSession(browser).SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword))
            .GetProperty("access_token").GetString()!;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_token"] = token });

        // An address ends up in the logs of every server on the way.
        using var response = inQuery
            ? await browser.GetAsync(new Uri($"/admin/participants?access_token={token}", UriKind.Relative), CancellationToken)
            : await browser.PostAsync(new Uri($"/admin/participants/{TestIdentity.Bank.Value}/suspend", UriKind.Relative), form, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Session_refreshedAllDay_endsEightHoursAfterSigningIn()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        var tokens = await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        for (var hour = 1; hour <= 7; hour++)
        {
            Api.Clock.Advance(TimeSpan.FromHours(1));
            using var refreshed = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
            tokens = await JsonAsync(refreshed);
        }

        Api.Clock.Advance(TimeSpan.FromMinutes(61));
        using var late = await session.RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
        late.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Session_authorizedAgainWithoutPassword_stillEndsEightHoursAfterSigningIn()
    {
        using var browser = Browser(Api);
        var session = new BackOfficeSession(browser);
        await session.SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        // The cookie of the login page is still valid, so this needs no password.
        Api.Clock.Advance(TimeSpan.FromMinutes((8 * 60) - 10));
        using var authorized = await session.AuthorizeAsync();
        var code = QueryHelpers.ParseQuery(authorized.Headers.Location!.Query)["code"].ToString();
        using var exchanged = await session.ExchangeAsync(code);
        exchanged.StatusCode.ShouldBe(HttpStatusCode.OK);
        var refreshToken = (await JsonAsync(exchanged)).GetProperty("refresh_token").GetString()!;

        Api.Clock.Advance(TimeSpan.FromMinutes(20));
        using var late = await session.RefreshAsync(refreshToken);

        late.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Participant_suspendedManyTimesAtOnce_isRecordedOnce()
    {
        using var browser = Browser(Api);
        var token = (await new BackOfficeSession(browser).SignInAsync(TestIdentity.AdminName, TestIdentity.AdminPassword))
            .GetProperty("access_token").GetString();

        for (var round = 1; round <= 5; round++)
        {
            foreach (var action in (string[])["suspend", "activate"])
            {
                var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
                    SendAsync(browser, HttpMethod.Post, $"/admin/participants/{TestIdentity.Bank.Value}/{action}", token)));
                responses.ShouldAllBe(response => response.StatusCode == HttpStatusCode.NoContent);
            }
        }

        await using var connection = new NpgsqlConnection(Postgres.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM participants.admin_actions WHERE actor = 'admin' AND action LIKE 'participant.%'", connection);
        (await command.ExecuteScalarAsync(CancellationToken)).ShouldBe(10L);
    }

    private static string TooManyFields() => string.Join('&', Enumerable.Range(0, 1100).Select(number => $"a{number}=1"));
}
