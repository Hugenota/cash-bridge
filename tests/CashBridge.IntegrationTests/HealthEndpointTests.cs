extern alias BackOffice;
extern alias DeviceSimulator;
extern alias ProviderSimulator;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CashBridge.IntegrationTests;

/// <summary>Hosts without a database. The API is covered by <see cref="ApiDatabaseTests"/>.</summary>
public abstract class HealthEndpointTests<TProgram>
    where TProgram : class
{
    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Healthy_probed_returns200(string path)
    {
        await using var factory = new WebApplicationFactory<TProgram>();

        (await ProbeAsync(factory, path)).ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task DependencyDown_probed_failsOnlyReadiness(string path, HttpStatusCode expected)
    {
        await using var original = new WebApplicationFactory<TProgram>();
        await using var factory = original.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddHealthChecks().AddCheck("dependency", () => HealthCheckResult.Unhealthy(), tags: ["ready"])));

        (await ProbeAsync(factory, path)).ShouldBe(expected);
    }

    private static async Task<HttpStatusCode> ProbeAsync(WebApplicationFactory<TProgram> factory, string path)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        return response.StatusCode;
    }
}

public sealed class BackOfficeHealthTests : HealthEndpointTests<BackOffice::Program>;

public sealed class ProviderSimulatorHealthTests : HealthEndpointTests<ProviderSimulator::Program>;

public sealed class DeviceSimulatorHealthTests : HealthEndpointTests<DeviceSimulator::Program>;
