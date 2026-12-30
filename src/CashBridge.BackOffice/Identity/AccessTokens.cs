using System.Net;
using System.Text.Json.Serialization;
using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Identity;

/// <summary>Gives the access token of a session and replaces it shortly before it expires.</summary>
internal sealed class AccessTokens(IHttpClientFactory httpClients, PlatformOptions options, StaffSessions sessions, TimeProvider clock)
{
    public const string HttpClientName = "cashbridge-token";
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    /// <param name="session">The session of the employee.</param>
    /// <param name="refused">A token that the API has just refused, so it is replaced before its time.</param>
    /// <param name="cancellationToken">Stops only the waiting for another refresh.</param>
    /// <returns>Null when the API has ended the session.</returns>
    public async Task<string?> GetAsync(StaffSession session, string? refused, CancellationToken cancellationToken)
    {
        if (IsUsable(session.Tokens, refused))
        {
            return session.Tokens.Access;
        }

        await session.Refreshing.WaitAsync(cancellationToken);
        try
        {
            // Another tab may have done it in the meantime.
            if (!IsUsable(session.Tokens, refused))
            {
                if (await RefreshAsync(session.Tokens.Refresh) is not { } tokens)
                {
                    sessions.End(session);

                    return null;
                }

                session.Tokens = tokens;
            }

            return session.Tokens.Access;
        }
        finally
        {
            session.Refreshing.Release();
        }
    }

    private bool IsUsable(StaffTokens tokens, string? refused) =>
        tokens.Access != refused && tokens.ExpiresAt - Margin > clock.GetUtcNow();

    /// <summary>Without cancellation, because closing a tab would lose the new refresh token, and the old one no longer works.</summary>
    private async Task<StaffTokens?> RefreshAsync(string refreshToken)
    {
        using var http = httpClients.CreateClient(HttpClientName);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = PlatformOptions.ClientId,
            ["client_secret"] = options.ClientSecret,
        });
        var requestedAt = clock.GetUtcNow();
        using var response = await http.PostAsync(new Uri("connect/token", UriKind.Relative), form, CancellationToken.None);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<TokenResponse>(CancellationToken.None)
            ?? throw new HttpRequestException("The token response is empty.");

        return new StaffTokens(answer.AccessToken, answer.RefreshToken, requestedAt + TimeSpan.FromSeconds(answer.ExpiresIn));
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public required string AccessToken { get; init; }

        [JsonPropertyName("refresh_token")]
        public required string RefreshToken { get; init; }

        [JsonPropertyName("expires_in")]
        public required int ExpiresIn { get; init; }
    }
}
