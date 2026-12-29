using System.Net;
using System.Net.Http.Json;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

public sealed class UnhandledErrorTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task UnhandledException_raised_returnsProblemWithoutDetails(string environment)
    {
        await using var api = Api.WithWebHostBuilder(host => host
            .UseEnvironment(environment)
            .ConfigureTestServices(services => services.AddSingleton<IStartupFilter, FailingPath>()));
        using var client = api.CreateClient();

        using var response = await client.GetAsync(new Uri("/fail", UriKind.Relative), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        body.ShouldNotContain("secret");
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(CancellationToken);
        problem!.Extensions["code"]!.ToString().ShouldBe("internal_error");
    }

    private sealed class FailingPath : IStartupFilter
    {
        // Added after the middleware of the API, so the exception passes through its error handling.
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Map("/fail", branch => branch.Run(_ => throw new InvalidOperationException("secret detail")));
        };
    }
}
