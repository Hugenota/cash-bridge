using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Devices;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class DevicesModule
{
    public static IServiceCollection AddDevicesModule(this IServiceCollection services, IConfiguration configuration) => services;

    public static IEndpointRouteBuilder MapDevicesEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
