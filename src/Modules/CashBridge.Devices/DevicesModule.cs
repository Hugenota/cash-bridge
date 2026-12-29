using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Devices;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class DevicesModule
{
    public static IServiceCollection AddDevicesModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddModuleDatabase<DevicesDbContext>(DevicesDbContext.Schema);
        services.AddScoped<IDeviceDirectory, DeviceDirectory>();
        services.AddScoped<DeviceRegistry>();
        services.AddScoped<IAuthorizationHandler, ActiveDeviceRequirement.Handler>();
        services.AddAuthorizationBuilder().AddPolicy(DevicePolicies.ActiveDevice, policy => policy
            .RequireAuthenticatedUser().AddRequirements(new ActiveDeviceRequirement()));

        return services;
    }

    public static IEndpointRouteBuilder MapDevicesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        AdminEndpoints.Map(endpoints);
        DeviceEndpoints.Map(endpoints);

        return endpoints;
    }
}
