using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace CashBridge.IntegrationTests.Infrastructure;

/// <summary>The test server has no network, so the test says where a request comes from. Without the header it comes from nowhere.</summary>
internal sealed class AddressFromHeader : IStartupFilter
{
    public const string Name = "X-Test-Address";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, following) =>
        {
            if (context.Request.Headers[Name].ToString() is { Length: > 0 } address)
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
            }

            return following(context);
        });
        next(app);
    };
}
