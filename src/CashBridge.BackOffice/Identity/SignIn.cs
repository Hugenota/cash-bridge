using CashBridge.BackOffice.Platform;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CashBridge.BackOffice.Identity;

/// <summary>
/// Signing in through the API (OpenID Connect, authorization code with PKCE). The browser keeps one cookie with the
/// identifier of the session, and the tokens never leave this server.
/// </summary>
internal static class SignIn
{
    public const string LogOutPath = "/logout";

    public const string ErrorPath = "/Error";

    private const string LiveConnectionPath = "/_blazor";

    public static void AddSignIn(this IServiceCollection services, PlatformOptions platform, bool development)
    {
        // The prefix makes a browser refuse the cookie without "Secure", which plain http in Development cannot have.
        var prefix = development ? "" : "__Host-";
        var secure = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        services.AddSingleton<StaffSessions>();
        services.AddSingleton<AccessTokens>();
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<StaffSessions>((options, sessions) => options.SessionStore = sessions);
        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.Cookie.Name = $"{prefix}cashbridge-backoffice";
                options.Cookie.SecurePolicy = secure;
                options.Cookie.HttpOnly = true;
                // The browser comes back here from the address of the API, so "Strict" would hide the new session.
                options.Cookie.SameSite = SameSiteMode.Lax;
                // The API ends the session after the same time, counted from the password.
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = false;
            })
            .AddOpenIdConnect(options => Configure(options, platform, secure));
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = $"{prefix}cashbridge-backoffice-antiforgery";
            options.Cookie.SecurePolicy = secure;
        });
        services.AddAuthorizationBuilder()
            // Everything that does not say otherwise needs a session. The API decides what the role allows.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        services.AddCascadingAuthenticationState();
    }

    /// <summary>Not a link, because any page could then sign the employee out.</summary>
    public static void MapLogOut(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(LogOutPath, async (HttpContext http, IAntiforgery antiforgery) =>
            await antiforgery.IsRequestValidAsync(http)
                ? Results.SignOut(
                    new AuthenticationProperties { RedirectUri = "/" },
                    [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme])
                : Results.BadRequest());

    private static void Configure(OpenIdConnectOptions options, PlatformOptions platform, CookieSecurePolicy secure)
    {
        options.MetadataAddress = new Uri(platform.BaseAddress, ".well-known/openid-configuration").ToString();
        options.RequireHttpsMetadata = platform.BaseAddress.Scheme == Uri.UriSchemeHttps;
        options.BackchannelTimeout = TimeSpan.FromSeconds(10);
        options.ClientId = PlatformOptions.ClientId;
        options.ClientSecret = platform.ClientSecret;
        options.ResponseType = OpenIdConnectResponseType.Code;
        // A form sent from another address would need cookies with "SameSite=None", which plain http cannot have.
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.Scope.Clear();
        foreach (var scope in new[] { "openid", "admin", "offline_access" })
        {
            options.Scope.Add(scope);
        }

        // StaffSessions takes the tokens over before anything is written to the browser.
        options.SaveTokens = true;
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "name";
        options.TokenValidationParameters.RoleClaimType = "role";
        options.DisableTelemetry = true;
        foreach (var cookie in new[] { options.CorrelationCookie, options.NonceCookie })
        {
            cookie.SameSite = SameSiteMode.Lax;
            cookie.SecurePolicy = secure;
        }

        options.Events.OnRedirectToIdentityProvider = context =>
        {
            // Not a page, so a script would follow the address of the login and never understand the answer.
            if (context.Request.Path.StartsWithSegments(LiveConnectionPath))
            {
                context.HttpContext.Features.Get<IStatusCodePagesFeature>()?.Enabled = false;
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.HandleResponse();

                return Task.CompletedTask;
            }

            // A browser reads two slashes at the start as the address of another server. After a real login, it would open a
            // page that somebody else has prepared, for example one that asks for the password again.
            if (context.Properties.RedirectUri is ['/', '/' or '\\', ..])
            {
                context.Properties.RedirectUri = "/";
            }

            context.ProtocolMessage.IssuerAddress = new Uri(platform.PublicAddress, "connect/authorize").ToString();

            return Task.CompletedTask;
        };
        options.Events.OnRedirectToIdentityProviderForSignOut = context =>
        {
            context.ProtocolMessage.IssuerAddress = new Uri(platform.PublicAddress, "connect/logout").ToString();
            // Instead of the identity token, which would end up in the history of the browser.
            context.ProtocolMessage.IdTokenHint = null;
            context.ProtocolMessage.ClientId = PlatformOptions.ClientId;

            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            // The page offers another try. An automatic one could go round forever.
            context.Response.Redirect(ErrorPath);
            context.HandleResponse();

            return Task.CompletedTask;
        };
    }
}
