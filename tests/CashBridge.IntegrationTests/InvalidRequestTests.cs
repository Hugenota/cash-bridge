using System.Net;
using System.Text;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests;

/// <summary>Requests that ASP.NET Core refuses before any endpoint of ours sees them.</summary>
public sealed class InvalidRequestTests(PostgresFixture postgres) : ApiTest(postgres)
{
    private const string Valid = """{"amount":{"minorUnits":100,"currency":"PLN"},"note":"x"}""";

    public static TheoryData<string, string> InvalidBodies => new MatrixTheoryData<string, string>(
        ["Development", "Production"],
        [
            "",
            "{",
            "null",
            """{"note":"x"}""",
            """{"amount":{"minorUnits":100,"currency":"PLN"}}""",
            """{"amount":{"minorUnits":100,"currency":"PLN"},"note":null}""",
            """{"amount":{"minorUnits":100,"currency":"USD"},"note":"x"}""",
            """{"amount":{"minorUnits":1.5,"currency":"PLN"},"note":"x"}""",
        ]);

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task Body_invalid_isRefusedWithCode(string environment, string body)
    {
        var (status, code, text) = await SendAsync(environment, HttpMethod.Post, "/probe", body);

        status.ShouldBe(HttpStatusCode.BadRequest);
        code.ShouldBe("invalid_request");
        text.ShouldNotContain("Exception");
    }

    [Fact]
    public async Task Body_valid_isAccepted() =>
        (await SendAsync("Production", HttpMethod.Post, "/probe", Valid)).Status.ShouldBe(HttpStatusCode.OK);

    [Theory]
    [InlineData("GET", "/nothing-here", null, HttpStatusCode.NotFound, "not_found")]
    [InlineData("GET", "/probe", null, HttpStatusCode.MethodNotAllowed, "method_not_allowed")]
    [InlineData("POST", "/probe", "text/plain", HttpStatusCode.UnsupportedMediaType, "unsupported_media_type")]
    public async Task Request_notMatchingAnyEndpoint_isRefusedWithCode(
        string method, string path, string? mediaType, HttpStatusCode expectedStatus, string expectedCode)
    {
        var (status, code, _) = await SendAsync("Production", new HttpMethod(method), path, Valid, mediaType ?? "application/json");

        status.ShouldBe(expectedStatus);
        code.ShouldBe(expectedCode);
    }

    private async Task<(HttpStatusCode Status, string? Code, string Text)> SendAsync(
        string environment, HttpMethod method, string path, string body, string mediaType = "application/json")
    {
        await using var api = Api.WithWebHostBuilder(host => host
            .UseEnvironment(environment)
            .ConfigureTestServices(services => services.AddSingleton<IStartupFilter, ProbeEndpoint>()));
        using var client = api.CreateClient();
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            request.Content = new StringContent(body, Encoding.UTF8, mediaType);
        }

        using var response = await client.SendAsync(request, CancellationToken);
        var text = await response.Content.ReadAsStringAsync(CancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return (response.StatusCode, null, text);
        }

        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");

        return (response.StatusCode, JsonDocument.Parse(text).RootElement.GetProperty("code").GetString(), text);
    }

    private sealed record ProbeRequest(Money Amount, string Note);

    private sealed class ProbeEndpoint : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.UseRouting();
            app.UseEndpoints(endpoints => endpoints.MapPost("/probe", (ProbeRequest request) => TypedResults.Ok(request.Note)));
        };
    }
}
