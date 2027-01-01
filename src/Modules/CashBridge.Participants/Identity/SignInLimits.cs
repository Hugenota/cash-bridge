using System.Security.Cryptography;
using System.Text;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace CashBridge.Participants.Identity;

internal sealed class SignInLimits(IdentitySettings settings, IAntiforgery antiforgery) : ISignInLimits
{
    private readonly byte[] _secret = HashOf(settings.BackOffice.ClientSecret);

    public bool IsTokenRequestOfBackOffice(HttpRequest request) =>
        request.Path == ConnectEndpoints.TokenPath
        && request.HasFormContentType
        && request.Form["client_id"] == BackOfficeSettings.ClientId
        // Hashes have the same length, so the time says nothing about the secret.
        && CryptographicOperations.FixedTimeEquals(HashOf(request.Form["client_secret"].ToString()), _secret);

    public Task ExplainAsync(HttpContext http) => LoginEndpoints.ExplainLimitAsync(http, antiforgery);

    private static byte[] HashOf(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
}
