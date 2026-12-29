using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Participants;

/// <summary>Adds a second provider, an operator, and one user of every role to the usual test host.</summary>
public abstract class IdentityTest(PostgresFixture postgres) : ApiTest(postgres)
{
    protected static readonly ParticipantId OtherProvider = ParticipantId.New();
    protected static readonly ParticipantId Operator = ParticipantId.New();
    protected static readonly string OtherSecret = TestIdentity.NewSecret();
    protected static readonly string OperatorSecret = TestIdentity.NewSecret();
    protected static readonly string StaffPassword = TestIdentity.NewSecret();

    protected static Dictionary<string, string?> Extras() => new()
    {
        [$"Participants:{OtherProvider.Value}:Name"] = "Other Provider",
        [$"Participants:{OtherProvider.Value}:Type"] = "Provider",
        [$"Participants:{OtherProvider.Value}:ClientId"] = "other-provider",
        [$"Participants:{OtherProvider.Value}:ClientSecret"] = OtherSecret,
        [$"Participants:{Operator.Value}:Name"] = "Operator <script>",
        [$"Participants:{Operator.Value}:Type"] = "Operator",
        [$"Participants:{Operator.Value}:ClientId"] = "operator",
        [$"Participants:{Operator.Value}:ClientSecret"] = OperatorSecret,
        ["Identity:Users:olga:Role"] = "Operations",
        ["Identity:Users:olga:Password"] = StaffPassword,
        ["Identity:Users:adam:Role"] = "Auditor",
        ["Identity:Users:adam:Password"] = StaffPassword,
    };

    protected WebApplicationFactory<Program> Host(
        Dictionary<string, string?>? settings = null, Action<IEndpointRouteBuilder>? endpoints = null, Action<IServiceCollection>? services = null) =>
        Api.WithWebHostBuilder(host =>
        {
            foreach (var (name, value) in settings ?? Extras())
            {
                host.UseSetting(name, value);
            }

            host.ConfigureTestServices(collection =>
            {
                services?.Invoke(collection);
                if (endpoints is not null)
                {
                    collection.AddSingleton<IStartupFilter>(new ExtraEndpoints(endpoints));
                }
            });
        });

    protected static HttpClient Browser(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    protected static async Task<HttpResponseMessage> RequestTokenAsync(
        HttpClient client, string clientId, string secret, string? scope = "partner.transactions")
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
        };
        if (scope is not null)
        {
            form["scope"] = scope;
        }

        using var content = new FormUrlEncodedContent(form);

        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), content, CancellationToken);
    }

    protected static async Task<string> TokenAsync(HttpClient client, string clientId, string secret)
    {
        using var response = await RequestTokenAsync(client, clientId, secret);
        response.EnsureSuccessStatusCode();

        return (await JsonAsync(response)).GetProperty("access_token").GetString()!;
    }

    protected static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);

    protected static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, CancellationToken);
    }

    /// <summary>Adds endpoints to the routes of the real host, so requests pass through its whole pipeline.</summary>
    private sealed class ExtraEndpoints(Action<IEndpointRouteBuilder> map) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => next(new Builder(app, map));

        private sealed class Builder(IApplicationBuilder app, Action<IEndpointRouteBuilder> map) : IApplicationBuilder
        {
            private bool _mapped;

            public IServiceProvider ApplicationServices { get => app.ApplicationServices; set => app.ApplicationServices = value; }

            public IFeatureCollection ServerFeatures => app.ServerFeatures;

            public IDictionary<string, object?> Properties => app.Properties;

            public RequestDelegate Build() => app.Build();

            public IApplicationBuilder New() => app.New();

            public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware)
            {
                // The host publishes its routes here only while it builds the pipeline.
                if (!_mapped && Properties.TryGetValue("__GlobalEndpointRouteBuilder", out var routes))
                {
                    _mapped = true;
                    map((IEndpointRouteBuilder)routes!);
                }

                app.Use(middleware);

                return this;
            }
        }
    }
}
