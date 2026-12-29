using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace CashBridge.Simulators.Provider.Platform;

/// <summary>Remembers the access token (OAuth 2.0 client credentials) until shortly before it expires.</summary>
internal sealed class AccessTokenSource(IHttpClientFactory httpClients, PlatformOptions options, TimeProvider clock)
{
    public const string HttpClientName = "cashbridge-token";
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    private (string Value, DateTimeOffset ValidUntil)? _token;

    public void Forget() => _token = null;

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
        _token = (token.AccessToken, requestedAt + TimeSpan.FromSeconds(token.ExpiresIn) - Margin);

        return token.AccessToken;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

internal sealed class AccessTokenHandler(AccessTokenSource tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(cancellationToken));
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            tokens.Forget();
        }

        return response;
    }
}
