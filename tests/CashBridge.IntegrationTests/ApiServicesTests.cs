using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

public sealed class ApiServicesTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Fact]
    public async Task Api_resolvesClock_returnsSystemTimeProvider()
    {
        // Not the shared factory, because it replaces the clock.
        await using var original = new WebApplicationFactory<Program>();
        await using var factory = original.WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:CashBridge", Postgres.ConnectionString);
            foreach (var (name, value) in TestIdentity.Settings)
            {
                host.UseSetting(name, value);
            }
        });

        factory.Services.GetService<TimeProvider>().ShouldBe(TimeProvider.System);
    }
}
