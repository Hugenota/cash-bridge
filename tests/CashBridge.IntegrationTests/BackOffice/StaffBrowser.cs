using System.Net;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>
/// The browser of an employee. It opens both applications, follows redirects between them, and keeps cookies as a real one,
/// so a cookie without the right address or without "Secure" is lost.
/// </summary>
internal sealed partial class StaffBrowser(IReadOnlyDictionary<string, HttpMessageHandler> applications) : IDisposable
{
    private readonly Dictionary<string, HttpMessageInvoker> _applications =
        applications.ToDictionary(pair => pair.Key, pair => new HttpMessageInvoker(pair.Value, disposeHandler: false));

    public CookieContainer Cookies { get; } = new();

    /// <summary>Every address that was opened, also the ones that only redirected.</summary>
    public List<Uri> Visited { get; } = [];

    /// <summary>The network address of the browser, or null when it does not matter.</summary>
    public string? NetworkAddress { get; init; }

    /// <summary>A path that a redirect does not reach, as when the other server is down.</summary>
    public string? UnreachablePath { get; set; }

    /// <summary>Every "Set-Cookie" header received so far.</summary>
    public List<string> SetCookies { get; } = [];

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public Task<Page> OpenAsync(string address) => OpenAsync(new Uri(address));

    public Task<Page> OpenAsync(Uri address) => FollowAsync(HttpMethod.Get, address, null);

    /// <summary>One request, without following a redirect.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri address, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, address) { Content = content };
        if (Cookies.GetCookieHeader(address) is { Length: > 0 } cookies)
        {
            request.Headers.Add("Cookie", cookies);
        }

        if (NetworkAddress is not null)
        {
            request.Headers.Add(AddressFromHeader.Name, NetworkAddress);
        }

        Visited.Add(address);
        var response = await _applications[address.Host].SendAsync(request, CancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var value in values)
            {
                SetCookies.Add(value);
                Cookies.SetCookies(address, value);
            }
        }

        return response;
    }

    /// <summary>Sends the only form of the page, together with its hidden fields.</summary>
    public Task<Page> SubmitAsync(Page page, params (string Name, string Value)[] fields)
    {
        var form = Form().Match(page.Html);
        form.Success.ShouldBeTrue($"no form on {page.Address}");
        var values = HiddenField().Matches(form.Value).ToDictionary(match => match.Groups[1].Value, match => WebUtility.HtmlDecode(match.Groups[2].Value));
        foreach (var (name, value) in fields)
        {
            values[name] = value;
        }

        var action = Action().Match(form.Value);

        return FollowAsync(
            HttpMethod.Post,
            action.Success ? new Uri(page.Address, WebUtility.HtmlDecode(action.Groups[1].Value)) : page.Address,
            new FormUrlEncodedContent(values));
    }

    public async Task<Page> SignInAsync(string address, string user, string password)
    {
        var login = await OpenAsync(address);
        login.Address.AbsolutePath.ShouldBe("/login");

        return await SubmitAsync(login, ("user", user), ("password", password));
    }

    public void Dispose()
    {
        foreach (var application in _applications.Values)
        {
            application.Dispose();
        }
    }

    private async Task<Page> FollowAsync(HttpMethod method, Uri address, HttpContent? content)
    {
        for (var step = 0; step < 15; step++)
        {
            using var response = await SendAsync(method, address, content);
            if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.SeeOther))
            {
                return new Page(address, response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
            }

            address = new Uri(address, response.Headers.Location!);
            if (address.AbsolutePath == UnreachablePath)
            {
                return new Page(address, HttpStatusCode.ServiceUnavailable, string.Empty);
            }

            (method, content) = (HttpMethod.Get, null);
        }

        throw new InvalidOperationException($"Too many redirects: {string.Join(' ', Visited)}");
    }

    [GeneratedRegex("<form.*?</form>", RegexOptions.Singleline)]
    private static partial Regex Form();

    [GeneratedRegex("<form[^>]* action=\"([^\"]+)\"")]
    private static partial Regex Action();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")]
    private static partial Regex HiddenField();
}

internal sealed record Page(Uri Address, HttpStatusCode Status, string Html);
