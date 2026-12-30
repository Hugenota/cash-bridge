extern alias BackOffice;

using System.Collections.Concurrent;
using BackOffice::CashBridge.BackOffice.Identity;
using BackOffice::CashBridge.BackOffice.Platform;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Participants;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>Runs the BackOffice next to the real API. The BackOffice calls it at an address that no browser knows, as in containers.</summary>
public abstract class BackOfficeTest(PostgresFixture postgres) : IdentityTest(postgres), IAsyncLifetime
{
    protected const string Home = TestIdentity.BackOfficeAddress;

    private protected RecordingLoggerProvider Logs { get; } = new();

    private protected WebApplicationFactory<Program> ApiHost { get; private set; } = null!;

    private protected WebApplicationFactory<BackOffice::Program> Staff { get; private set; } = null!;

    private protected StaffBrowser Employee { get; private set; } = null!;

    private protected ApiGate Gate { get; private set; } = null!;

    /// <summary>The only session that the BackOffice remembers.</summary>
    private protected StaffSession Session => Sessions.ShouldHaveSingleItem();

    private protected IReadOnlyCollection<StaffSession> Sessions => Staff.Services.GetRequiredService<StaffSessions>().All;

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        // The library that checks the token of the login reads the system clock.
        Api.Clock.SetUtcNow(DateTimeOffset.UtcNow);
        await InitializeAsync();
        ApiHost = Host(services: services => services.AddSingleton<IStartupFilter, AddressFromHeader>());
        Gate = new ApiGate(ApiHost.Server.CreateHandler());
        Staff = BackOfficeHost.Create(Gate).WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddLogging(logging => logging.AddProvider(Logs).AddFilter<RecordingLoggerProvider>("", LogLevel.Trace));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Api.Clock);
            services.AddSingleton<IStartupFilter, AddressFromHeader>();
        }));
        Employee = NewBrowser();
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        Employee.Dispose();
        await Staff.DisposeAsync();
        Gate.Dispose();
        Logs.Dispose();
        await DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>What a live connection of the signed-in employee has for itself.</summary>
    private protected (AdminApi Api, SessionWatch Watch) OpenScreen()
    {
        var services = Staff.Services.CreateScope().ServiceProvider;
        ((IHostEnvironmentAuthenticationStateProvider)services.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(Session.Ticket.Principal)));

        return (services.GetRequiredService<AdminApi>(), services.GetRequiredService<SessionWatch>());
    }

    private protected StaffBrowser NewBrowser(string? networkAddress = null) => new(new Dictionary<string, HttpMessageHandler>
    {
        ["backoffice.test"] = Staff.Server.CreateHandler(),
        ["cashbridge.test"] = ApiHost.Server.CreateHandler(),
    })
    {
        NetworkAddress = networkAddress,
    };

    /// <summary>Stands between the BackOffice and the API, and sees what the BackOffice sends.</summary>
    internal sealed class ApiGate(HttpMessageHandler api) : DelegatingHandler(api)
    {
        public ConcurrentQueue<(Uri Address, string? Token)> Requests { get; } = [];

        /// <summary>Answers instead of the API when it returns something.</summary>
        public Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Instead { get; set; }

        public int CountOf(string path) => Requests.Count(request => request.Address.AbsolutePath == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((request.RequestUri!, request.Headers.Authorization?.Parameter));

            return (Instead is null ? null : await Instead(request)) ?? await base.SendAsync(request, cancellationToken);
        }
    }
}
