using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CashBridge.Simulators.Device.Journal;

namespace CashBridge.Simulators.Device.Platform;

/// <summary>
/// Gets access tokens by signing a short-lived proof with the private key (private_key_jwt, RFC 7523), and remembers each
/// one until shortly before its end.
/// </summary>
internal sealed class DeviceTokens(IHttpClientFactory httpClients, IdentityStore identities, ServerClock clock)
{
    public const string HttpClientName = "cashbridge-token";
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    private (DeviceIdentity Owner, string Value, DateTimeOffset ValidUntil)? _token;
    private string? _issuer;

    public void Forget() => _token = null;

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        var identity = identities.Current ?? throw new InvalidOperationException("The device is not registered.");
        if (_token is { } known && known.Owner == identity && known.ValidUntil > clock.Now)
        {
            return known.Value;
        }

        using var http = httpClients.CreateClient(HttpClientName);
        // The proof must name the issuer exactly as the server does. The first answer also sets the clock.
        _issuer ??= (await http.GetFromJsonAsync<Discovery>(new Uri(".well-known/openid-configuration", UriKind.Relative), cancellationToken))!.Issuer;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = "device.operate",
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = CreateProof(identity, _issuer, clock.Now),
        });
        using var response = await http.PostAsync(new Uri("connect/token", UriKind.Relative), form, cancellationToken);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
            ?? throw new HttpRequestException("The token response is empty.");
        _token = (identity, token.AccessToken, clock.Now + TimeSpan.FromSeconds(token.ExpiresIn) - Margin);

        return token.AccessToken;
    }

    private static string CreateProof(DeviceIdentity identity, string issuer, DateTimeOffset now)
    {
        var content = $"{Encode(new { alg = "ES256", typ = "client-authentication+jwt" })}.{Encode(new
        {
            iss = identity.DeviceId,
            sub = identity.DeviceId,
            aud = issuer,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(1).ToUnixTimeSeconds(),
            jti = Guid.NewGuid(),
        })}";
        var signature = identity.Key.SignData(System.Text.Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256);

        return $"{content}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Encode<T>(T part) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(part));

    private sealed record Discovery([property: JsonRequired] string Issuer);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token"), JsonRequired] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

internal sealed class DeviceTokenHandler(DeviceTokens tokens) : DelegatingHandler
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
