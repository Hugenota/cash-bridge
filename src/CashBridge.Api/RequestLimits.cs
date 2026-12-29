using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace CashBridge.Api;

/// <summary>Limits of one instance of the API. They stop a mistake or an attack of one client from blocking the others.</summary>
internal static class RequestLimits
{
    /// <summary>The largest real request, a signed result of a device, has less than 4 KB.</summary>
    public const int MaxBodySize = 64 * 1024;

    private const int RequestsPerMinute = 600;
    private const int LoginAttemptsPerMinute = 30;

    /// <summary>Attempts to log in or to register a device, counted by address. Must run before authentication, which already answers wrong secrets.</summary>
    public static IApplicationBuilder UseLoginLimit(this IApplicationBuilder app) => app.UseRateLimiter(Options(context =>
        HttpMethods.IsPost(context.Request.Method)
        && (context.Request.Path.StartsWithSegments("/connect")
            || context.Request.Path.StartsWithSegments("/login")
            || context.Request.Path.StartsWithSegments("/v1/device/registration"))
            ? PerMinute(Address(context), LoginAttemptsPerMinute)
            : RateLimitPartition.GetNoLimiter("")));

    /// <summary>All requests, counted by API client, user or device. Must run after authentication.</summary>
    public static IApplicationBuilder UseRequestLimit(this IApplicationBuilder app) => app.UseRateLimiter(Options(context =>
        PerMinute(context.User.FindFirst("sub") is { } caller ? $"sub {caller.Value}" : $"ip {Address(context)}", RequestsPerMinute)));

    private static string Address(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static RateLimitPartition<string> PerMinute(string caller, int requests) =>
        RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = requests,
            Window = TimeSpan.FromMinutes(1),
        });

    private static RateLimiterOptions Options(Func<HttpContext, RateLimitPartition<string>> partition) => new()
    {
        GlobalLimiter = PartitionedRateLimiter.Create(partition),
        RejectionStatusCode = StatusCodes.Status429TooManyRequests,
        OnRejected = (context, _) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay))
            {
                context.HttpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            return ValueTask.CompletedTask;
        },
    };
}
