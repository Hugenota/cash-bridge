extern alias DeviceSimulator;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Devices;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using DeviceSimulator::CashBridge.Simulators.Device.Cash;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using DeviceSimulator::CashBridge.Simulators.Device.Failures;
using DeviceSimulator::CashBridge.Simulators.Device.Platform;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using DeviceJournal = DeviceSimulator::CashBridge.Simulators.Device.Journal.DeviceJournal;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>
/// Runs the simulated device against the real API. Only the endpoints of sessions are played by the test, because they
/// belong to another module. The test takes every step of the device itself.
/// </summary>
public abstract class AtmTest(PostgresFixture postgres) : DeviceTest(postgres), IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("atm-").FullName;

    private WebApplicationFactory<Program> _platform = null!;
    private WebApplicationFactory<DeviceSimulator::Program>? _device;

    private protected string DataDirectory => _directory;

    /// <summary>The dispenser of the simulator with its files, and the way to cause failures.</summary>
    private protected virtual bool UsesRealDispenser => false;

    private protected FakeSessions Sessions { get; } = new();

    private protected TestDispenser Dispenser { get; } = new();

    private protected FakeNetwork Network { get; } = new();

    private protected RecordingLoggerProvider Logs { get; } = new();

    /// <summary>The clock of the device, which may be wrong.</summary>
    private protected FakeTimeProvider DeviceClock { get; private set; } = null!;

    private protected Guid DeviceId { get; private set; }

    private protected AtmEngine Atm { get; private set; } = null!;

    private protected DeviceFailures Failures => GetService<DeviceFailures>();

    private protected AtmView View => Atm.Current;

    public new async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _platform = Host(endpoints: Sessions.Map);
        UseServer(_platform);
        DeviceClock = Api.Clock;
        DeviceId = await CreateDeviceAsync();
    }

    public new async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _platform.DisposeAsync();
        Logs.Dispose();
        Directory.Delete(_directory, recursive: true);
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Starts the process of the device, with a registration code when it is new.</summary>
    private protected async Task StartAsync(bool withCode = false, bool withWorkers = false, FakeTimeProvider? clock = null, string code = "")
    {
        DeviceClock = clock ?? DeviceClock;
        code = withCode ? await CreateCodeAsync(DeviceId) : code;
        _device = new WebApplicationFactory<DeviceSimulator::Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("CashBridge:BaseAddress", Caller.BaseAddress!.ToString());
            host.UseSetting("Device:DataDirectory", _directory);
            host.UseSetting("Device:MillisecondsPerNote", "0");
            host.UseSetting("Demo:Failures", UsesRealDispenser ? "true" : "false");
            host.UseSetting("Device:RegistrationCode", code);
            foreach (var (denomination, count) in TestDispenser.Full)
            {
                host.UseSetting($"Device:Cassettes:{denomination}", count.ToString(CultureInfo.InvariantCulture));
            }

            host.UseSetting("Logging:LogLevel:Default", "Trace");
            host.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(Logs);
                services.AddSingleton<TimeProvider>(DeviceClock);
                if (!UsesRealDispenser)
                {
                    services.AddSingleton<ICashDispenser>(Dispenser);
                }

                foreach (var client in new[] { PlatformClient.HttpClientName, DeviceTokens.HttpClientName })
                {
                    services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() =>
                        new FakeNetwork.Handler(Network, Api.Clock) { InnerHandler = _platform.Server.CreateHandler() });
                }

                if (!withWorkers)
                {
                    services.RemoveAll<IHostedService>();
                }
            });
        });
        Atm = _device.Services.GetRequiredService<AtmEngine>();
        if (!withWorkers)
        {
            await StepAsync();
        }
    }

    /// <summary>Ends the process, whatever it was doing.</summary>
    private protected async Task StopAsync()
    {
        if (_device is not null)
        {
            await _device.DisposeAsync();
            _device = null;
        }
    }

    private protected async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    /// <summary>From now on every read of the journal fails.</summary>
    private protected void LoseJournal() => _device!.Services.GetRequiredService<DeviceJournal>().Dispose();

    /// <summary>Loads pages of the running device.</summary>
    private protected T GetService<T>()
        where T : notnull => _device!.Services.GetRequiredService<T>();

    private protected HttpClient CreateBrowser() => _device!.CreateClient();

    private protected Task StepAsync() => Atm.StepAsync(CancellationToken);

    /// <summary>Passes on both sides, even when the device has a clock of its own.</summary>
    private protected void PassTime(TimeSpan time)
    {
        Api.Clock.AdvanceAndSettle(time);
        if (DeviceClock != Api.Clock)
        {
            DeviceClock.AdvanceAndSettle(time);
        }
    }

    private protected async Task StartWithdrawalAsync(long amount = 38_000) =>
        (await Atm.StartAsync(amount, CancellationToken)).ShouldBe(StartAnswer.Started, string.Join('\n', Logs.Messages));

    /// <summary>The bank confirms the payment and the platform orders it.</summary>
    private protected async Task<DispenseOrder> AuthorizeAsync(long amount = 38_000)
    {
        Sessions.Status = "Authorized";
        var order = new DispenseOrder(
            Guid.CreateVersion7(), TransactionId.New(), new DeviceId(DeviceId), new Money(amount, Currency.PLN), Api.Clock.GetUtcNow().AddSeconds(30));
        await using var scope = _platform.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDispenseCommands>().OrderAsync(order, CancellationToken);

        return order;
    }

    /// <summary>What the platform knows about the command.</summary>
    private protected async Task<List<string>> EventsAsync(DispenseOrder order)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT event_name || coalesce(' ' || (payload -> 'dispensed' ->> 'minorUnits'), '') FROM devices.outbox_messages
            WHERE payload ->> 'commandId' = $1 ORDER BY id
            """, connection)
        {
            Parameters = { new() { Value = order.CommandId.ToString() } },
        };
        var events = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            events.Add(reader.GetString(0).Replace("devices.dispense_", "", StringComparison.Ordinal));
        }

        return events;
    }

    /// <summary>The cassettes that a person would find. They survive a restart of the device.</summary>
    private protected sealed class TestDispenser : ICashDispenser
    {
        public static readonly Notes Full = new(new Dictionary<long, int> { [50_000] = 10, [20_000] = 10, [10_000] = 10, [5_000] = 10, [2_000] = 10 });

        private Notes _cassettes = Notes.None;

        public long PaidOut => Full.Total - _cassettes.Total;

        public int Calls { get; private set; }

        /// <summary>Turns the ordered notes into those that leave the device.</summary>
        public Func<Notes, Notes> Behaviour { get; set; } = notes => notes;

        /// <summary>What happens after the notes left. Returns normally, throws, or never ends.</summary>
        public Func<Task> Ending { get; set; } = () => Task.CompletedTask;

        public async Task<Notes> DispenseAsync(Notes notes)
        {
            Calls++;
            var dispensed = Behaviour(notes);
            _cassettes = _cassettes.Minus(dispensed);
            await Ending();

            return dispensed;
        }

        public Task<Notes> TakeBackAsync(Notes dispensed) => Task.FromResult(Notes.None);

        public Notes Load() => _cassettes = Full;

        public Notes Count() => _cassettes;

        public Notes CountTakenBack() => Notes.None;
    }

    /// <summary>One session at a time, in the state that the test gives it.</summary>
    private protected sealed class FakeSessions
    {
        public const string QrContent = "https://cashbridge.test/s#secret-token-of-the-session";

        public string Status { get; set; } = "WaitingForScan";

        public DateTimeOffset ExpiresAt { get; set; }

        /// <summary>An answer that the platform should never give.</summary>
        public bool HidesDeadline { get; set; }

        public bool IsBusy { get; set; }

        /// <summary>True when nobody has taken the command over, so the platform can still withdraw it.</summary>
        public bool IsCancellable { get; set; }

        public List<string> CancelKeys { get; } = [];

        public List<Guid> Opened { get; } = [];

        public void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
        {
            // Goes before the endpoints of the platform, once it has them.
            var sessions = app.MapGroup("/v1/device/sessions").WithOrder(-1).RequireAuthorization(DevicePolicies.ActiveDevice);
            sessions.MapPost("", (JsonElement request, HttpContext http, TimeProvider clock) =>
            {
                request.GetProperty("operationType").GetString().ShouldBe("Withdrawal");
                request.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("PLN");
                http.Request.Headers["Idempotency-Key"].ToString().ShouldNotBeEmpty();
                if (IsBusy)
                {
                    http.Response.Headers.RetryAfter = "5";

                    return Results.Problem(statusCode: 409, extensions: new Dictionary<string, object?> { ["code"] = "device_busy" });
                }

                var id = Guid.CreateVersion7();
                Opened.Add(id);
                (Status, ExpiresAt) = ("WaitingForScan", clock.GetUtcNow().AddSeconds(120));

                return Results.Ok(new { sessionId = id, qrContent = QrContent, expiresAt = ExpiresAt });
            });
            sessions.MapGet("{id:guid}", View);
            sessions.MapPost("{id:guid}/cancel", (Guid id, HttpContext http) =>
            {
                // The platform repeats its first answer to a repeated key, also after the situation has changed.
                var key = http.Request.Headers["Idempotency-Key"].ToString();
                var isRepeated = CancelKeys.Contains(key);
                CancelKeys.Add(key);
                if (Status == "Authorized" && (isRepeated || !IsCancellable))
                {
                    return Results.Problem(statusCode: 409, extensions: new Dictionary<string, object?> { ["code"] = "invalid_transition" });
                }

                Status = "Ended";

                return View(id);
            });
        }

        private IResult View(Guid id)
        {
            id.ShouldBe(Opened[^1]);

            return Results.Ok(new { sessionId = id, status = Status, expiresAt = !HidesDeadline && Status.StartsWith("Waiting", StringComparison.Ordinal) ? ExpiresAt : (DateTimeOffset?)null });
        }
    }

    /// <summary>A connection that can lose a request or its answer.</summary>
    private protected sealed class FakeNetwork
    {
        private int _results;

        /// <summary>How many results have been sent.</summary>
        public int Results => _results;

        /// <summary>Requests whose path ends so never arrive.</summary>
        public string? LosesRequest { get; set; }

        /// <summary>Requests whose path ends so are carried out, but the device does not learn about it.</summary>
        public string? LosesAnswer { get; set; }

        /// <summary>Requests whose path ends so get a refusal that the device does not expect.</summary>
        public string? Refuses { get; set; }

        /// <summary>The last access token, to look for it in logs.</summary>
        public AuthenticationHeaderValue? Authorization { get; private set; }

        public sealed class Handler(FakeNetwork network, TimeProvider serverClock) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                network.Authorization = request.Headers.Authorization ?? network.Authorization;
                if (path.EndsWith("/result", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref network._results);
                }

                if (network.LosesRequest is { } lost && path.EndsWith(lost, StringComparison.Ordinal))
                {
                    throw new HttpRequestException("The cable is out.");
                }

                if (network.Refuses is { } refused && path.EndsWith(refused, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { code = "invalid_transition" }) };
                }

                var response = await base.SendAsync(request, cancellationToken);
                response.Headers.Date = serverClock.GetUtcNow();
                if (network.LosesAnswer is { } unanswered && path.EndsWith(unanswered, StringComparison.Ordinal))
                {
                    response.Dispose();

                    throw new HttpRequestException("The answer was lost.");
                }

                return response;
            }
        }
    }
}
