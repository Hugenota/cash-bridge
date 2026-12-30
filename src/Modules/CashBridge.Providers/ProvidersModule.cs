using System.Net.Http.Headers;
using CashBridge.Providers.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace CashBridge.Providers;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ProvidersModule
{
    public static IServiceCollection AddProvidersModule(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        foreach (var connection in ProviderConnection.ReadAll(configuration, allowHttp: environment.IsDevelopment()))
        {
            services.AddSingleton(connection);
            services.AddProviderHttpClient(connection);
        }

        return services.AddHttpClient().AddSingleton<IProviderGatewayRegistry, ProviderGatewayRegistry>();
    }

    public static IEndpointRouteBuilder MapProvidersEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;

    private static void AddProviderHttpClient(this IServiceCollection services, ProviderConnection connection) =>
        services
            .AddHttpClient(connection.HttpClientName, http =>
            {
                http.BaseAddress = connection.BaseAddress;
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
                // Also covers reading the body, which the timeout below does not see.
                http.Timeout = TimeSpan.FromSeconds(10);
                http.MaxResponseContentBufferSize = 64 * 1024;
            })
            // The key and the hold must not travel to an address that a provider's answer names.
            .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false)
            .AddResilienceHandler("provider", (pipeline, context) =>
            {
                pipeline.TimeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();
                // No retry here: only RecoveringProviderGateway knows when sending again is allowed.
                pipeline
                    .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                    {
                        SamplingDuration = TimeSpan.FromSeconds(30),
                        MinimumThroughput = 10,
                        FailureRatio = 0.5,
                        BreakDuration = TimeSpan.FromSeconds(15),
                    })
                    .AddTimeout(TimeSpan.FromSeconds(5));
            });
}
