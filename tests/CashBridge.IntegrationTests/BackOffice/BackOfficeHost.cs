extern alias BackOffice;

using System.Security.Claims;
using System.Text.Encodings.Web;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashBridge.IntegrationTests.BackOffice;

internal static class BackOfficeHost
{
    public static readonly IReadOnlyDictionary<string, string> Settings = new Dictionary<string, string>
    {
        ["CashBridge:BaseAddress"] = "https://api.internal/",
        ["CashBridge:PublicAddress"] = TestIdentity.Settings["Identity:Issuer"],
        ["CashBridge:ClientSecret"] = TestIdentity.BackOfficeSecret,
    };

    /// <param name="api">Receives everything that the BackOffice sends to the API. Without it there is no API.</param>
    public static WebApplicationFactory<BackOffice::Program> Create(HttpMessageHandler? api = null)
    {
        api ??= new NoApi();
        var factory = new WebApplicationFactory<BackOffice::Program>();
        // The cookies have the attribute "Secure".
        factory.ClientOptions.BaseAddress = new Uri(TestIdentity.BackOfficeAddress);

        return factory.WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Production");
            // Published files lie next to the application. Without publishing, only Development finds them by itself.
            host.UseStaticWebAssets();
            foreach (var (name, value) in Settings)
            {
                host.UseSetting(name, value);
            }

            host.ConfigureTestServices(services =>
            {
                services.ConfigureAll<OpenIdConnectOptions>(options => options.BackchannelHttpHandler = api);
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = api));
            });
        });
    }

    /// <summary>For tests about pages. Every request comes from the same employee, and there is no API.</summary>
    public static WebApplicationFactory<BackOffice::Program> CreateSignedIn() =>
        Create().WithWebHostBuilder(host => host.ConfigureTestServices(services => services
            .AddAuthentication(options => options.DefaultAuthenticateScheme = SignedIn.Scheme)
            .AddScheme<AuthenticationSchemeOptions, SignedIn>(SignedIn.Scheme, null)));

    private sealed class NoApi : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("There is no API in this test.");
    }

    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public new const string Scheme = "signed-in";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = new ClaimsIdentity([new Claim("sub", "1"), new Claim("name", "olga"), new Claim("role", "Operations")], Scheme, "name", "role");

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(user), Scheme)));
        }
    }
}
