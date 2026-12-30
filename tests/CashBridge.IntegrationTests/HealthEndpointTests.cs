extern alias BackOffice;

using System.Net;
using CashBridge.IntegrationTests.BackOffice;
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
        await using var factory = CreateHost();

        (await ProbeAsync(factory, path)).ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task DependencyDown_probed_failsOnlyReadiness(string path, HttpStatusCode expected)
    {
        await using var original = CreateHost();
        await using var factory = original.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddHealthChecks().AddCheck("dependency", () => HealthCheckResult.Unhealthy(), tags: ["ready"])));

        (await ProbeAsync(factory, path)).ShouldBe(expected);
    }

    protected virtual WebApplicationFactory<TProgram> CreateHost() => new();

    private static async Task<HttpStatusCode> ProbeAsync(WebApplicationFactory<TProgram> factory, string path)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        return response.StatusCode;
    }
}

public sealed class BackOfficeHealthTests : HealthEndpointTests<BackOffice::Program>
{
    // It does not start without its settings.
    protected override WebApplicationFactory<BackOffice::Program> CreateHost() => BackOfficeHost.Create();
}
