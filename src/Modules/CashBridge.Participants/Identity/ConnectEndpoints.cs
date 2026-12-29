using System.Security.Claims;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

/// <summary>
/// The endpoints of the OAuth 2.0 and OpenID Connect server. OpenIddict has already checked the client, its secret or its signature, the
/// address, the scopes and the code. These methods only decide whose token it will be.
/// </summary>
internal static class ConnectEndpoints
{
    private const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/connect/token", IssueTokenAsync).AllowAnonymous();
        endpoints.MapMethods("/connect/authorize", [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync).AllowAnonymous();
        endpoints.MapMethods("/connect/logout", [HttpMethods.Get, HttpMethods.Post], (Delegate)LogOutAsync).AllowAnonymous();
    }

    private static async Task<IResult> IssueTokenAsync(
        HttpContext http, ParticipantsDbContext context, UserManager<IdentityUser<Guid>> users, CancellationToken cancellationToken)
    {
        var request = http.GetOpenIddictServerRequest()!;
        if (request.IsClientCredentialsGrantType())
        {
            return request.HasScope(AccessScopes.DeviceOperate)
                ? IssueDeviceToken(request)
                : await IssuePartnerTokenAsync(request, context, cancellationToken);
        }

        // The code or the refresh token says who signed in. The role is read again, because it may have changed.
        var ticket = await http.AuthenticateAsync(Scheme);
        var user = await users.FindByIdAsync(ticket.Principal!.GetClaim(Claims.Subject)!);

        return user is null
            ? Refuse(Errors.InvalidGrant, "The user no longer exists.")
            : Results.SignIn(await UserPrincipalAsync(users, user, ticket.Principal!), null, Scheme);
    }

    private static async Task<IResult> IssuePartnerTokenAsync(
        OpenIddictRequest request, ParticipantsDbContext context, CancellationToken cancellationToken)
    {
        if (request.GetScopes().IsEmpty)
        {
            return Refuse(Errors.InvalidScope, "The scope is missing.");
        }

        var participant = await context.Participants.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ClientId == request.ClientId, cancellationToken);
        if (participant is null)
        {
            return Refuse(Errors.UnauthorizedClient, "The client does not belong to a participant.");
        }

        var identity = NewIdentity();
        identity.SetClaim(Claims.Subject, request.ClientId)
            .SetClaim(ParticipantClaims.ParticipantId, participant.Id.Value.ToString())
            .SetClaim(IdentityServices.ParticipantType, participant.Type.ToString())
            .SetScopes(request.GetScopes())
            .SetResources(IdentityServices.Audience)
            .SetDestinations(static _ => [Destinations.AccessToken]);

        return Results.SignIn(new ClaimsPrincipal(identity), null, Scheme);
    }

    /// <summary>Only devices are registered with this scope, and the identifier of a device is its <c>client_id</c>.</summary>
    private static IResult IssueDeviceToken(OpenIddictRequest request)
    {
        var identity = NewIdentity();
        identity.SetClaim(Claims.Subject, request.ClientId)
            .SetClaim(DeviceClaims.DeviceId, request.ClientId)
            .SetScopes(request.GetScopes())
            .SetResources(IdentityServices.Audience)
            .SetDestinations(static _ => [Destinations.AccessToken]);

        return Results.SignIn(new ClaimsPrincipal(identity), null, Scheme);
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext http, UserManager<IdentityUser<Guid>> users)
    {
        var request = http.GetOpenIddictServerRequest()!;
        var session = (await http.AuthenticateAsync(IdentityServices.LoginScheme)).Principal;
        var user = session is null ? null : await users.FindByIdAsync(session.GetClaim(Claims.Subject)!);

        if (user is null || user.SecurityStamp != session!.GetClaim(LoginEndpoints.SecurityStamp))
        {
            return request.HasPromptValue(PromptValues.None)
                ? Refuse(Errors.LoginRequired, "The user is not signed in.")
                : Results.Challenge(
                    new AuthenticationProperties
                    {
                        RedirectUri = http.Request.Path + QueryString.Create(
                            http.Request.HasFormContentType ? http.Request.Form : http.Request.Query),
                    },
                    [IdentityServices.LoginScheme]);
        }

        var requested = new ClaimsPrincipal(NewIdentity());
        requested.SetScopes(request.GetScopes());

        return Results.SignIn(await UserPrincipalAsync(users, user, requested), null, Scheme);
    }

    private static async Task<IResult> LogOutAsync(HttpContext http)
    {
        await http.SignOutAsync(IdentityServices.LoginScheme);

        // OpenIddict sends the browser back to the BackOffice, or to "/" when the request did not name its address.
        return Results.SignOut(new AuthenticationProperties { RedirectUri = "/" }, [Scheme]);
    }

    /// <summary>Keeps the scopes and the internal claims of the granted ticket, and takes the rest from the database.</summary>
    private static async Task<ClaimsPrincipal> UserPrincipalAsync(
        UserManager<IdentityUser<Guid>> users, IdentityUser<Guid> user, ClaimsPrincipal granted)
    {
        var identity = NewIdentity(granted.Claims);
        identity.SetClaim(Claims.Subject, user.Id.ToString())
            .SetClaim(Claims.Name, user.UserName)
            .SetClaims(Claims.Role, [.. await users.GetRolesAsync(user)])
            .SetResources(IdentityServices.Audience)
            .SetDestinations(static claim => claim.Type is Claims.Name or Claims.Role
                ? [Destinations.AccessToken, Destinations.IdentityToken]
                : [Destinations.AccessToken]);

        return new ClaimsPrincipal(identity);
    }

    private static ClaimsIdentity NewIdentity(IEnumerable<Claim>? claims = null) => new(claims, Scheme, Claims.Name, Claims.Role);

    private static IResult Refuse(string error, string description) => Results.Forbid(
        new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }),
        [Scheme]);
}
