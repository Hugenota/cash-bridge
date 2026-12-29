using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CashBridge.Sessions;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class SessionsModule
{
    public static IServiceCollection AddSessionsModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SessionsOptions>()
            .Bind(configuration.GetSection(SessionsOptions.Section))
            .Validate<IHostEnvironment>(
                (options, environment) => options.IsValid(environment.IsDevelopment()),
                "Sessions:QrPrefix must look like \"https://host/s#\". Plain http is accepted only in Development.")
            .ValidateOnStart();

        return services
            .AddModuleDatabase<SessionsDbContext>(SessionsDbContext.Schema)
            .AddScoped<ISessions, SessionService>();
    }

    public static IEndpointRouteBuilder MapSessionsEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
