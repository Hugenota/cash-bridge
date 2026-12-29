using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Providers;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ProvidersModule
{
    public static IServiceCollection AddProvidersModule(this IServiceCollection services, IConfiguration configuration) => services;

    public static IEndpointRouteBuilder MapProvidersEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
