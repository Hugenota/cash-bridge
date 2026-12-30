using System.Security.Cryptography;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

/// <summary>The OAuth 2.0 and OpenID Connect server, the check of its tokens, and the access policies.</summary>
internal static class IdentityServices
{
    /// <summary>The audience of every access token.</summary>
    public const string Audience = "cashbridge-api";

    public const string ParticipantType = "participant_type";

    /// <summary>The scheme of the login page. The API itself never accepts a cookie.</summary>
    public const string LoginScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static void AddIdentity(this IServiceCollection services, IdentitySettings settings, bool development)
    {
        services.AddSingleton(settings);
        services.AddEmployees();
        services.AddLoginCookies(development);
        services.AddTokens(settings, development);
        services.AddPolicies();
        // At the level Trace these two write whole tokens. The full names win over a setting for "OpenIddict".
        services.AddLogging(logging => logging
            .AddFilter("OpenIddict.Server.OpenIddictServerDispatcher", LogLevel.Warning)
            .AddFilter("OpenIddict.Validation.OpenIddictValidationDispatcher", LogLevel.Warning));
        services.AddHostedService<IdentitySeeder>();
        services.AddHostedService<TokenCleaner>();
    }

    private static void AddEmployees(this IServiceCollection services)
    {
        services.AddIdentityCore<IdentityUser<Guid>>(options =>
            {
                // IdentitySettings checks the length. Rules about kinds of characters do not make a password stronger.
                options.Password = new PasswordOptions
                {
                    RequireDigit = false,
                    RequireLowercase = false,
                    RequireUppercase = false,
                    RequireNonAlphanumeric = false,
                };
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<ParticipantsDbContext>();
        services.AddSingleton<SignInGate>();
        services.AddSingleton<ISignInLimits, SignInLimits>();
        services.AddScoped<PasswordLogin>();
        services.AddScoped<StaffSession>();
    }

    private static void AddLoginCookies(this IServiceCollection services, bool development)
    {
        // The prefix makes a browser refuse the cookie without "Secure", which plain http in Development cannot have.
        var prefix = development ? "" : "__Host-";
        var secure = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
            .AddCookie(LoginScheme, options =>
            {
                options.Cookie.Name = $"{prefix}cashbridge-login";
                options.Cookie.SecurePolicy = secure;
                options.Cookie.HttpOnly = true;
                // The BackOffice sends the browser here from another address, so "Strict" would hide the session.
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = LoginEndpoints.Path;
                options.ReturnUrlParameter = LoginEndpoints.ReturnUrl;
                // As long as a working day. Refresh tokens end at the same moment, see ConnectEndpoints.SessionEnd.
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = false;
            });
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = $"{prefix}cashbridge-antiforgery";
            options.Cookie.SecurePolicy = secure;
        });
    }

    private static void AddTokens(this IServiceCollection services, IdentitySettings settings, bool development) =>
        services.AddOpenIddict()
            .AddCore(options => options
                .UseEntityFrameworkCore()
                .UseDbContext<ParticipantsDbContext>()
                .ReplaceDefaultEntities<Guid>())
            .AddServer(options =>
            {
                options.SetIssuer(settings.Issuer)
                    .SetTokenEndpointUris("connect/token")
                    .SetAuthorizationEndpointUris("connect/authorize")
                    .SetEndSessionEndpointUris("connect/logout")
                    .AllowClientCredentialsFlow()
                    .AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange()
                    .RegisterScopes(AccessScopes.PartnerTransactions, AccessScopes.DeviceOperate, AccessScopes.Admin)
                    .SetAccessTokenLifetime(TimeSpan.FromMinutes(10))
                    .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(1))
                    .Configure(server => server.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain))
                    // Without keys in the configuration, which only Development allows, tokens end with the process.
                    .AddSigningKey(settings.SigningKey ?? new RsaSecurityKey(RSA.Create(2048)))
                    .AddEventHandler(ClientAssertions.OnlyES256.Descriptor)
                    .AddEventHandler(ClientAssertions.OnlyOnceAndWithCurrentKey.Descriptor)
                    .AddEventHandler(ClientAssertions.SaveBeforeAnswer.Descriptor)
                    .AddEncryptionKey(settings.EncryptionKey ?? new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)));

                var host = options.UseAspNetCore()
                    .EnableTokenEndpointPassthrough()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough();
                if (development)
                {
                    host.DisableTransportSecurityRequirement();
                }
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                // Only the header may carry a token. An address ends up in the logs of every server on the way.
                options.UseAspNetCore()
                    .DisableAccessTokenExtractionFromQueryString()
                    .DisableAccessTokenExtractionFromBodyForm();
                options.AddAudiences(Audience)
                    // Asks the database about every token, so a revoked one stops working at once.
                    .EnableTokenEntryValidation()
                    // And about its session. A token saved at the moment of signing out is not among those revoked with it.
                    .EnableAuthorizationEntryValidation()
                    // The same process issues and checks tokens, so there is no difference of clocks to forgive.
                    .Configure(validation => validation.TokenValidationParameters.ClockSkew = TimeSpan.Zero);
            });

    private static void AddPolicies(this IServiceCollection services) =>
        services.AddAuthorizationBuilder()
            .AddPolicy(AccessPolicies.Partner, policy => policy
                .RequireScope(AccessScopes.PartnerTransactions).RequireClaim(ParticipantClaims.ParticipantId))
            .AddPolicy(AccessPolicies.Provider, policy => policy
                .RequireScope(AccessScopes.PartnerTransactions).RequireClaim(ParticipantClaims.ParticipantId)
                .RequireClaim(ParticipantType, nameof(Contracts.ParticipantType.Provider)))
            .AddPolicy(AccessPolicies.Device, policy => policy
                .RequireScope(AccessScopes.DeviceOperate).RequireClaim(DeviceClaims.DeviceId))
            .AddPolicy(AccessPolicies.AdminRead, policy => policy
                .RequireScope(AccessScopes.Admin).RequireClaim(Claims.Role, Enum.GetNames<StaffRole>()))
            .AddPolicy(AccessPolicies.AdminManage, policy => policy
                .RequireScope(AccessScopes.Admin).RequireClaim(Claims.Role, nameof(StaffRole.Admin)))
            .AddPolicy(AccessPolicies.AdminDecide, policy => policy
                .RequireScope(AccessScopes.Admin).RequireClaim(Claims.Role, nameof(StaffRole.Operations)))
            .SetDefaultPolicy(Closed)
            .SetFallbackPolicy(Closed);

    /// <summary>An endpoint without the name of a policy is a mistake, so nobody can call it. A path without an endpoint gives 404.</summary>
    private static AuthorizationPolicy Closed => new AuthorizationPolicyBuilder()
        .RequireAssertion(context => context.Resource is HttpContext http && http.GetEndpoint() is null)
        .Build();

    private static AuthorizationPolicyBuilder RequireScope(this AuthorizationPolicyBuilder policy, string scope) =>
        policy.RequireAuthenticatedUser().RequireAssertion(context => context.User.HasScope(scope));
}
