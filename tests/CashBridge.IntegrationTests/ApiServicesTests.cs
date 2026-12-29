using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

public sealed class ApiServicesTests
{
    [Fact]
    public async Task Api_resolvesClock_returnsSystemTimeProvider()
    {
        await using var factory = new WebApplicationFactory<Program>();

        factory.Services.GetService<TimeProvider>().ShouldBe(TimeProvider.System);
    }
}
