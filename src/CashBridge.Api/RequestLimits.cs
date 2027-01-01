using System.Globalization;
using System.Threading.RateLimiting;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace CashBridge.Api;

/// <summary>Limits of one instance of the API. They stop a mistake or an attack of one client from blocking the others.</summary>
internal static class RequestLimits
{
    /// <summary>The largest real request, a signed result of a device, has less than 4 KB.</summary>
    public const int MaxBodySize = 64 * 1024;

    private const int RequestsPerMinute = 600;
    private const int LoginAttemptsPerMinute = 30;
    private const int ReadinessChecksPerMinute = 60;

    /// <summary>
    /// Requests that reach the database without a token, counted by address. Must run before authentication, which itself
    /// answers everything under /connect and /.well-known.
    /// </summary>
    public static IApplicationBuilder UseAnonymousLimit(this IApplicationBuilder app)
    {
        var signIn = app.ApplicationServices.GetRequiredService<ISignInLimits>();

        return app.UseRateLimiter(Options(context =>
        {
            var (path, address) = (context.Request.Path, Address(context));

            return path.StartsWithSegments("/health/ready") ? PerMinute($"ready {address}", ReadinessChecksPerMinute)
                // All employees come from its one address, and it limits the visitors itself. Strangers would use up a shared limit.
                : signIn.IsTokenRequestOfBackOffice(context.Request) ? RateLimitPartition.GetNoLimiter("backoffice")
                : HttpMethods.IsPost(context.Request.Method)
                    && (path.StartsWithSegments("/connect") || path.StartsWithSegments("/login") || path.StartsWithSegments("/v1/device/registration"))
                    ? PerMinute($"login {address}", LoginAttemptsPerMinute)
                : path.StartsWithSegments("/connect") || path.StartsWithSegments("/.well-known") ? PerMinute(address, RequestsPerMinute)
                : RateLimitPartition.GetNoLimiter("");
        }, signIn.ExplainAsync));
    }

    /// <summary>All requests, counted by API client, user or device. Must run after authentication.</summary>
    public static IApplicationBuilder UseRequestLimit(this IApplicationBuilder app) => app.UseRateLimiter(Options(context =>
        PerMinute(context.User.FindFirst("sub") is { } caller ? $"sub {caller.Value}" : $"ip {Address(context)}", RequestsPerMinute)));

    private static string Address(HttpContext context) => ClientAddress.Of(context.Connection.RemoteIpAddress);

    private static RateLimitPartition<string> PerMinute(string caller, int requests) =>
        RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = requests,
            Window = TimeSpan.FromMinutes(1),
        });

    private static RateLimiterOptions Options(
        Func<HttpContext, RateLimitPartition<string>> partition, Func<HttpContext, Task>? explain = null) => new()
        {
            GlobalLimiter = PartitionedRateLimiter.Create(partition),
            RejectionStatusCode = StatusCodes.Status429TooManyRequests,
            OnRejected = async (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                if (explain is not null)
                {
                    await explain(context.HttpContext);
                }
            },
        };
}
