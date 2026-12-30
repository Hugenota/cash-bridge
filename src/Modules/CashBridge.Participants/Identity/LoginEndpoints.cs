using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

/// <summary>The page where an employee enters a password. It has no script and nothing from another address.</summary>
internal static class LoginEndpoints
{
    public const string Path = "/login";
    public const string ReturnUrl = "returnUrl";
    public const string SecurityStamp = "security_stamp";

    // The same colors as in the BackOffice. The browser chooses between light and dark.
    private const string Style = """
        *{box-sizing:border-box}
        :root{color-scheme:light dark;--page:#f5f7fb;--card:#fff;--text:#14213a;--soft:#51607a;--line:#e0e6ef;--field:#7f8da4;--main:#2355d9;--on-main:#fff;--bad:#fdeaea;--on-bad:#a32323}
        @media(prefers-color-scheme:dark){:root{--page:#0d1424;--card:#151e31;--text:#e6ebf5;--soft:#a5b1c7;--line:#29354d;--field:#6c7a96;--main:#86abff;--on-main:#0b1530;--bad:#431c22;--on-bad:#ffb3b6}}
        body{font:16px/1.5 Inter,system-ui,sans-serif;margin:0;min-height:100vh;display:grid;grid-template-rows:auto 1fr;background:var(--page);color:var(--text)}
        header{padding:6px 16px;text-align:center;font-size:14px;background:#fff3cd;color:#664d03}
        main{place-self:center}
        form{width:min(400px,calc(100vw - 32px));padding:32px;margin:24px 0;background:var(--card);border:1px solid var(--line);border-radius:12px}
        svg{display:block;width:40px;height:40px;border-radius:10px;background:var(--main);color:var(--on-main)}
        h1{font-size:22px;line-height:1.3;margin:20px 0 4px}form p{margin:0;color:var(--soft)}
        form [role=alert]{margin-top:16px;padding:12px 14px;border-radius:8px;background:var(--bad);color:var(--on-bad)}
        label{display:block;margin-top:16px;font-weight:500}
        input{display:block;width:100%;min-height:44px;margin-top:6px;padding:0 12px;font:inherit;color:inherit;background:var(--card);border:1px solid var(--field);border-radius:8px}
        button{width:100%;min-height:44px;margin-top:24px;font:inherit;font-weight:500;color:var(--on-main);background:var(--main);border:0;border-radius:8px}
        :focus-visible{outline:2px solid var(--main);outline-offset:2px}
        """;

    private static readonly string ContentSecurityPolicy =
        $"default-src 'none'; style-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Style)))}'; "
        + "base-uri 'none'; frame-ancestors 'none'";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, (HttpContext http, IAntiforgery antiforgery, string returnUrl = "") =>
            IsAllowed(returnUrl) ? Page(http, antiforgery, error: null) : Results.BadRequest()).AllowAnonymous();
        endpoints.MapPost(Path, SignInAsync).AllowAnonymous();
    }

    private static async Task<IResult> SignInAsync(
        HttpContext http,
        IAntiforgery antiforgery,
        SignInGate gate,
        PasswordLogin login,
        StaffSession session,
        CancellationToken cancellationToken,
        string returnUrl = "")
    {
        if (!IsAllowed(returnUrl) || !http.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(cancellationToken);
        var address = http.Connection.RemoteIpAddress;
        // Only now, because a slow sender of the form must not keep a place.
        using var place = gate.Enter();
        if (!place.IsAcquired)
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers.RetryAfter = "5";

            return Page(http, antiforgery, "Too many people are signing in right now. Try again in a few seconds.");
        }

        if (await login.FindAsync(form["user"].ToString(), form["password"].ToString(), address, cancellationToken) is not { } user)
        {
            return Page(http, antiforgery, "The user name or the password is not correct.");
        }

        // The new cookie replaces the old one, and then nothing in this browser could end the earlier session.
        if ((await http.AuthenticateAsync(IdentityServices.LoginScheme)).Principal?.FindFirst(StaffSession.Id) is { } earlier)
        {
            await session.EndAsync(earlier.Value, cancellationToken);
        }

        return TypedResults.SignIn(
            PrincipalOf(user, await session.BeginAsync(user.Id, cancellationToken)), new() { RedirectUri = returnUrl }, IdentityServices.LoginScheme);
    }

    /// <summary>The limit of requests has refused the form before it came here.</summary>
    public static async Task ExplainLimitAsync(HttpContext http, IAntiforgery antiforgery)
    {
        if (http.Request.Path == Path && IsAllowed(http.Request.Query[ReturnUrl].ToString()))
        {
            await Page(http, antiforgery, "Too many sign-in attempts from your network. Try again in a minute.").ExecuteAsync(http);
        }
    }

    /// <summary>
    /// The page is only a step of the authorization, so it never sends the browser anywhere else. The authorization endpoint
    /// encodes its parameters, so any other character means a forged address, which could not be sent in a header anyway.
    /// </summary>
    private static bool IsAllowed(string returnUrl) =>
        returnUrl.StartsWith("/connect/authorize?", StringComparison.Ordinal)
        && returnUrl.All(character => character is > ' ' and <= '~');

    private static ClaimsPrincipal PrincipalOf(IdentityUser<Guid> user, string session) => new(new ClaimsIdentity(
        [
            new Claim(Claims.Subject, user.Id.ToString()),
            new Claim(SecurityStamp, user.SecurityStamp!),
            new Claim(StaffSession.Id, session),
        ],
        IdentityServices.LoginScheme));

    private static IResult Page(HttpContext http, IAntiforgery antiforgery, string? error)
    {
        var token = antiforgery.GetAndStoreTokens(http);
        http.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";

        return Results.Content($"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width">
            <title>CashBridge: Sign in to BackOffice</title>
            <style>{Style}</style>
            </head>
            <body>
            <header>Demo version. Funds are simulated.</header>
            <main>
            <form method="post">
            <svg viewBox="0 0 40 40" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 16h16m-5-5 5 5-5 5M28 25H12m5 5-5-5 5-5"/></svg>
            <h1>Sign in to BackOffice</h1>
            <p>CashBridge employee account</p>
            {(error is null ? "" : $"<p role=\"alert\">{error}</p>")}
            <label>User name <input name="user" autocomplete="username" required autofocus></label>
            <label>Password <input name="password" type="password" autocomplete="current-password" required></label>
            <input type="hidden" name="{token.FormFieldName}" value="{HtmlEncoder.Default.Encode(token.RequestToken!)}">
            <button>Sign in</button>
            </form>
            </main>
            </body>
            </html>
            """, "text/html; charset=utf-8");
    }
}
