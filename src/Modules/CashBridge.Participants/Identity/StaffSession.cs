using System.Security.Claims;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

/// <summary>
/// The session that begins with the password. It is an authorization of OpenIddict: every code and token of the session
/// belongs to it, and the cookie of the login page only names it. So the end of the session also ends copies of all of them.
/// </summary>
internal sealed class StaffSession(IOpenIddictApplicationManager clients, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens)
{
    /// <summary>The claim in the cookie with the identifier of the session.</summary>
    public const string Id = "session_id";

    public async Task<string> BeginAsync(Guid user, CancellationToken cancellationToken)
    {
        var client = (await clients.FindByClientIdAsync(BackOfficeSettings.ClientId, cancellationToken))!;
        var authorization = await authorizations.CreateAsync(
            new ClaimsIdentity(),
            user.ToString(),
            (await clients.GetIdAsync(client, cancellationToken))!,
            AuthorizationTypes.AdHoc,
            [],
            cancellationToken);

        return (await authorizations.GetIdAsync(authorization, cancellationToken))!;
    }

    public async Task<bool> IsOpenAsync(string id, CancellationToken cancellationToken) =>
        await authorizations.FindByIdAsync(id, cancellationToken) is { } session
        && await authorizations.HasStatusAsync(session, Statuses.Valid, cancellationToken);

    public async Task EndAsync(string id, CancellationToken cancellationToken)
    {
        if (await authorizations.FindByIdAsync(id, cancellationToken) is { } session)
        {
            await authorizations.TryRevokeAsync(session, cancellationToken);
            await tokens.RevokeByAuthorizationIdAsync(id, cancellationToken);
        }
    }
}
