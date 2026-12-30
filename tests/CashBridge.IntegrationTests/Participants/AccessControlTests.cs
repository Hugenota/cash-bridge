using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Participants;

public sealed class AccessControlTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    /// <summary>Every new public endpoint must be added here on purpose.</summary>
    private static readonly string[] PublicEndpoints =
        ["/health/live", "/health/ready", "/connect/token", "/connect/authorize", "/connect/logout", "/login",
        "/v1/device/registration"];

    [Fact]
    public async Task EveryEndpoint_calledWithoutToken_isRefusedUnlessPublicOnPurpose()
    {
        var endpoints = Endpoints();
        endpoints.ShouldNotBeEmpty();

        foreach (var (method, path, endpoint) in endpoints)
        {
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                PublicEndpoints.ShouldContain(path);
                continue;
            }

            using var response = await SendAsync(Client, method, path, token: null);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{method} {path}");
        }
    }

    [Fact]
    public async Task EveryEndpointOfAnotherKindOfClient_calledByPartner_isForbidden()
    {
        var token = await TokenAsync(Client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        var foreign = Endpoints()
            .Where(e => e.Path.StartsWith("/admin", StringComparison.Ordinal) || e.Path.StartsWith("/v1/device", StringComparison.Ordinal))
            .Where(e => !PublicEndpoints.Contains(e.Path))
            .ToList();
        foreign.ShouldContain(e => e.Path.StartsWith("/admin", StringComparison.Ordinal));
        foreign.ShouldContain(e => e.Path.StartsWith("/v1/device", StringComparison.Ordinal));

        foreach (var (method, path, _) in foreign)
        {
            using var response = await SendAsync(Client, method, path, token);
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{method} {path}");
        }
    }

    /// <summary>Asking only for "any valid token" would let a bank into a page for employees, so it is closed as well.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndpointWithoutPolicy_called_isClosedToEveryone(bool authorizationWithoutName)
    {
        await using var host = Host(endpoints: app =>
        {
            var endpoint = app.MapGet("/probe/forgotten", () => "secret");
            if (authorizationWithoutName)
            {
                endpoint.RequireAuthorization();
            }
        });
        using var client = host.CreateClient();
        var token = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);

        using var anonymous = await SendAsync(client, HttpMethod.Get, "/probe/forgotten", token: null);
        using var partner = await SendAsync(client, HttpMethod.Get, "/probe/forgotten", token);

        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        partner.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/admin/participants", HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData("/nothing-here", HttpStatusCode.NotFound, "not_found")]
    public async Task Refusal_ofThePlatformItself_isProblemWithCode(string path, HttpStatusCode status, string code)
    {
        using var response = await SendAsync(Client, HttpMethod.Get, path, token: null);

        response.StatusCode.ShouldBe(status);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe(code);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("eyJhbGciOiJub25lIn0.eyJzdWIiOiJkZW1vLWJhbmsiLCJzY29wZSI6ImFkbWluIn0.")]
    public async Task ForgedToken_sent_isRefused(string token)
    {
        using var response = await SendAsync(Client, HttpMethod.Get, "/admin/participants", token);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ManyLoginAttemptsFromOneAddress_sent_areLimited()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var response = await RequestTokenAsync(Client, TestIdentity.BankClientId, "wrong");
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter.ShouldNotBeNull();
                (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("too_many_requests");
            }
        }

        statuses.Count(status => status == HttpStatusCode.Unauthorized).ShouldBe(30);
        statuses[^1].ShouldBe(HttpStatusCode.TooManyRequests);
        using var health = await SendAsync(Client, HttpMethod.Get, "/health/live", token: null);
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>These are answered before the limit of all requests, or are needed by it, so they have limits of their own.</summary>
    [Theory]
    [InlineData("/connect/authorize", 600)]
    [InlineData("/.well-known/openid-configuration", 600)]
    [InlineData("/health/ready", 60)]
    public async Task ManyAnonymousRequestsFromOneAddress_sent_areLimited(string path, int limit)
    {
        var statuses = await Task.WhenAll(Enumerable.Range(0, limit + 5).Select(async _ =>
        {
            using var response = await SendAsync(Client, HttpMethod.Get, path, token: null);
            return response.StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.TooManyRequests).ShouldBe(5);
        using var health = await SendAsync(Client, HttpMethod.Get, "/health/live", token: null);
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ManyRequestsOfOneClient_sent_doNotBlockAnother()
    {
        await using var host = Host(endpoints: app => app
            .MapGet("/probe", () => Results.Ok()).RequireAuthorization(CashBridge.Participants.Contracts.AccessPolicies.Partner));
        using var client = host.CreateClient();
        var bank = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        var other = await TokenAsync(client, "other-provider", OtherSecret);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 610).Select(async _ =>
        {
            using var response = await SendAsync(client, HttpMethod.Get, "/probe", bank);
            return response.StatusCode;
        }));
        using var otherAnswer = await SendAsync(client, HttpMethod.Get, "/probe", other);

        statuses.Count(status => status == HttpStatusCode.OK).ShouldBe(600);
        statuses.Count(status => status == HttpStatusCode.TooManyRequests).ShouldBe(10);
        otherAnswer.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task BodyAboveTheLimit_sent_isRefused()
    {
        Api.UseKestrel(0);
        Api.StartServer();
        using var content = new StringContent(new string('a', 70_000), System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await Client.PostAsync(new Uri("/connect/token", UriKind.Relative), content, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("request_too_large");
    }

    private List<(HttpMethod Method, string Path, RouteEndpoint Endpoint)> Endpoints() =>
        [.. Api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(
                endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"],
                (endpoint, method) => (new HttpMethod(method), PathOf(endpoint), endpoint))];

    private static string PathOf(RouteEndpoint endpoint) => "/" + string.Join('/', endpoint.RoutePattern.PathSegments
        .Select(segment => string.Concat(segment.Parts.Select(part =>
            part is Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal ? literal.Content : Guid.Empty.ToString()))));
}
