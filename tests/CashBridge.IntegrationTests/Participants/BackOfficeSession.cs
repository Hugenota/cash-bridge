using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;

namespace CashBridge.IntegrationTests.Participants;

/// <summary>Signs in the way a browser and the BackOffice do together.</summary>
internal sealed partial class BackOfficeSession(HttpClient browser)
{
    public const string RedirectUri = TestIdentity.BackOfficeAddress + "signin-oidc";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public string Verifier { get; } = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public Dictionary<string, string?> AuthorizeParameters() => new()
    {
        ["client_id"] = TestIdentity.BackOfficeClientId,
        ["redirect_uri"] = RedirectUri,
        ["response_type"] = "code",
        ["scope"] = "openid admin offline_access",
        ["state"] = "the-state",
        ["nonce"] = "the-nonce",
        ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
        ["code_challenge_method"] = "S256",
    };

    public async Task<HttpResponseMessage> AuthorizeAsync(Dictionary<string, string?>? parameters = null) =>
        await browser.GetAsync(
            new Uri(QueryHelpers.AddQueryString("/connect/authorize", parameters ?? AuthorizeParameters()), UriKind.Relative), CancellationToken);

    /// <summary>Opens the login page that the authorization endpoint points to and sends the form.</summary>
    public async Task<HttpResponseMessage> LogInAsync(string user, string password)
    {
        using var challenge = await AuthorizeAsync();
        challenge.StatusCode.ShouldBe(HttpStatusCode.Redirect);

        return await SubmitAsync(challenge.Headers.Location!.PathAndQuery(), user, password);
    }

    public async Task<HttpResponseMessage> SubmitAsync(string loginPath, string user, string password)
    {
        var page = await browser.GetStringAsync(new Uri(loginPath, UriKind.Relative), CancellationToken);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user"] = user,
            ["password"] = password,
            ["__RequestVerificationToken"] = AntiforgeryToken.Match(page).Groups[1].Value,
        });

        return await browser.PostAsync(new Uri(loginPath, UriKind.Relative), form, CancellationToken);
    }

    public async Task<string> CodeAsync(string user, string password)
    {
        using var login = await LogInAsync(user, password);
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var authorized = await browser.GetAsync(login.Headers.Location, CancellationToken);

        return CodeFrom(authorized);
    }

    /// <summary>Gets tokens with the cookie alone, as another page of the same browser does.</summary>
    public async Task<JsonElement> SignInAgainAsync()
    {
        using var authorized = await AuthorizeAsync();
        using var response = await ExchangeAsync(CodeFrom(authorized));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
    }

    public async Task<HttpResponseMessage> ExchangeAsync(string code, string? verifier = null, HttpClient? through = null) =>
        await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier ?? Verifier,
        }, through);

    public async Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken });

    /// <summary>The complete way from the login page to tokens.</summary>
    public async Task<JsonElement> SignInAsync(string user, string password)
    {
        using var response = await ExchangeAsync(await CodeAsync(user, password));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
    }

    private static string CodeFrom(HttpResponseMessage authorized)
    {
        authorized.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var location = authorized.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).ShouldBe(RedirectUri);
        var query = QueryHelpers.ParseQuery(location.Query);
        query["state"].ToString().ShouldBe("the-state");

        return query["code"].ToString();
    }

    private async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> parameters, HttpClient? through = null)
    {
        parameters["client_id"] = TestIdentity.BackOfficeClientId;
        parameters["client_secret"] = TestIdentity.BackOfficeSecret;
        using var form = new FormUrlEncodedContent(parameters);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") { Content = form };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await (through ?? browser).SendAsync(request, CancellationToken);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken { get; }
}

internal static class LocationExtensions
{
    public static string PathAndQuery(this Uri location) => location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
}
