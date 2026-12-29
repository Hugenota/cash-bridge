using CashBridge.Participants.Contracts;
using CashBridge.Participants.Identity;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CashBridge.Participants;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ParticipantsModule
{
    public static IServiceCollection AddParticipantsModule(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddModuleDatabase<ParticipantsDbContext>(ParticipantsDbContext.Schema);
        services.AddScoped<IParticipantDirectory, ParticipantDirectory>();
        services.AddScoped<IDeviceClients, DeviceClients>();
        services.AddIdentity(IdentitySettings.Read(configuration, environment.IsDevelopment()), environment.IsDevelopment());

        return services;
    }

    public static IEndpointRouteBuilder MapParticipantsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ConnectEndpoints.Map(endpoints);
        LoginEndpoints.Map(endpoints);
        AdminEndpoints.Map(endpoints);

        return endpoints;
    }
}
