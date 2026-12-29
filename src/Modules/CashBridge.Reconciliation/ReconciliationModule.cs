using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Reconciliation;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ReconciliationModule
{
    public static IServiceCollection AddReconciliationModule(this IServiceCollection services, IConfiguration configuration) => services;

    public static IEndpointRouteBuilder MapReconciliationEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
