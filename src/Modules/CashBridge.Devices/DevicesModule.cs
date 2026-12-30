using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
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
        services.AddScoped<DispenseCommands>();
        services.AddScoped<IDispenseCommands>(provider => provider.GetRequiredService<DispenseCommands>());
        services.AddScoped<DeviceJournals>();
        services.AddScoped<IDeviceJournals>(provider => provider.GetRequiredService<DeviceJournals>());
        services.AddSignalR();
        services.AddSingleton<CommandBell>().AddHostedService(provider => provider.GetRequiredService<CommandBell>());
        services.AddSingleton<DeviceConnections>().AddHostedService(provider => provider.GetRequiredService<DeviceConnections>());
        services.AddScoped<IAuthorizationHandler, ActiveDeviceRequirement.Handler>();
        services.AddAuthorizationBuilder().AddPolicy(DevicePolicies.ActiveDevice, policy => policy
            .RequireAuthenticatedUser().AddRequirements(new ActiveDeviceRequirement()));

        return services;
    }

    public static IEndpointRouteBuilder MapDevicesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        AdminEndpoints.Map(endpoints);
        DeviceEndpoints.Map(endpoints);
        CommandEndpoints.Map(endpoints);
        JournalEndpoints.Map(endpoints);
        endpoints.MapHub<DeviceHub>("/hubs/device").RequireAuthorization(DevicePolicies.ActiveDevice);

        return endpoints;
    }
}
