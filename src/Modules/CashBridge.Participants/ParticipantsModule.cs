using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Participants;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ParticipantsModule
{
    public static IServiceCollection AddParticipantsModule(this IServiceCollection services, IConfiguration configuration) => services;

    public static IEndpointRouteBuilder MapParticipantsEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
