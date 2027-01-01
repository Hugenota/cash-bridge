using System.Threading.RateLimiting;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace CashBridge.BackOffice.Identity;

/// <summary>
/// Limits how often one visitor comes back from the login. Each return makes this server ask the API for tokens, even when
/// the code is made up, and the API cannot see who the visitor is.
/// </summary>
internal static class ReturnLimit
{
    /// <summary>The same as the limit of passwords in the API.</summary>
    private const int ReturnsPerMinute = 30;

    /// <summary>Must run before authentication, which itself answers the return.</summary>
    public static IApplicationBuilder UseReturnLimit(this IApplicationBuilder app)
    {
        var path = app.ApplicationServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme).CallbackPath;

        return app.UseRateLimiter(new RateLimiterOptions
        {
            GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => context.Request.Path == path
                ? RateLimitPartition.GetFixedWindowLimiter(ClientAddress.Of(context.Connection.RemoteIpAddress), _ => new()
                {
                    PermitLimit = ReturnsPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                })
                : RateLimitPartition.GetNoLimiter("")),
            // The same page as after any other sign-in that failed. A bare 429 would become "Page not found".
            OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Redirect(SignIn.ErrorPath);

                return ValueTask.CompletedTask;
            },
        });
    }
}
