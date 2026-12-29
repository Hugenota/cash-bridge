using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Settlement;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class SettlementModule
{
    public static IServiceCollection AddSettlementModule(this IServiceCollection services, IConfiguration configuration) => services;

    public static IEndpointRouteBuilder MapSettlementEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
