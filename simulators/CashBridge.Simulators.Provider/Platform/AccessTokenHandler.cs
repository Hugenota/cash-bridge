using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace CashBridge.Simulators.Provider.Platform;

/// <summary>Remembers the access token (OAuth 2.0 client credentials) until shortly before it expires.</summary>
internal sealed class AccessTokenSource(IHttpClientFactory httpClients, PlatformOptions options, TimeProvider clock)
{
    public const string HttpClientName = "cashbridge-token";
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    // A class, because many requests read it while one of them replaces it.
    private KnownToken? _token;

    /// <summary>Only the refused token, because another request may have brought a new one in the meantime.</summary>
    public void Forget(string token)
    {
        if (_token is { } known && known.Value == token)
        {
            Interlocked.CompareExchange(ref _token, null, known);
        }
    }

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        if (_token is { } known && known.ValidUntil > clock.GetUtcNow())
        {
            return known.Value;
        }

        using var http = httpClients.CreateClient(HttpClientName);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
            ["scope"] = "partner.transactions",
        });
        var requestedAt = clock.GetUtcNow();
        using var response = await http.PostAsync(new Uri("connect/token", UriKind.Relative), form, cancellationToken);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
            ?? throw new HttpRequestException("The token response is empty.");
        _token = new KnownToken(token.AccessToken, requestedAt + TimeSpan.FromSeconds(token.ExpiresIn) - Margin);

        return token.AccessToken;
    }

    private sealed class KnownToken(string value, DateTimeOffset validUntil)
    {
        public string Value => value;

        public DateTimeOffset ValidUntil => validUntil;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>
/// CashBridge can refuse a token before its time, for example after a restart with new keys. Then the same request is sent
/// once more with a new token.
/// </summary>
internal sealed class AccessTokenHandler(AccessTokenSource tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        var response = await SendAsync(request, token, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        tokens.Forget(token);
        token = await tokens.GetAsync(cancellationToken);
        response = await SendAsync(request, token, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            tokens.Forget(token);
        }

        return response;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string token, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return base.SendAsync(request, cancellationToken);
    }
}
