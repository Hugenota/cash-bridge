using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

/// <summary>Checks refusals and failures as a partner sees them: through HTTP.</summary>
public sealed class ProblemResponseTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Theory]
    [InlineData(StatusCodes.Status409Conflict)]
    [InlineData(StatusCodes.Status500InternalServerError)]
    public async Task Refusal_returnedByEndpoint_keepsItsOwnCode(int status)
    {
        using var response = await GetAsync(
            context => new Error("session_expired", "The session has expired.").ToProblem(status).ExecuteAsync(context));

        ((int)response.StatusCode).ShouldBe(status);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        problem.GetProperty("status").GetInt32().ShouldBe(status);
        problem.GetProperty("detail").GetString().ShouldBe("The session has expired.");
        problem.GetProperty("code").GetString().ShouldBe("session_expired");
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/xml")]
    [InlineData("*/*")]
    public async Task UnhandledException_clientAcceptsOtherFormat_hidesDetails(string accept)
    {
        using var response = await GetAsync(_ => throw new InvalidOperationException("secret detail"), accept);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldNotContain("secret");
    }

    private async Task<HttpResponseMessage> GetAsync(RequestDelegate handler, string? accept = null)
    {
        await using var api = Api.WithWebHostBuilder(host => host.ConfigureTestServices(
            services => services.AddSingleton<IStartupFilter>(new ProbePath(handler))));
        using var client = api.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
        if (accept is not null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        return await client.SendAsync(request, CancellationToken);
    }

    private sealed class ProbePath(RequestDelegate handler) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Map("/probe", branch => branch.Run(handler));
        };
    }
}
