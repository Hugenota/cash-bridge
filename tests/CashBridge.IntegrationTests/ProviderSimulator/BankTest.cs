extern alias ProviderSimulator;

using System.Collections.Concurrent;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ProviderSimulator::CashBridge.Simulators.Provider.Bank;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;
using ProviderSimulator::CashBridge.Simulators.Provider.Failures;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>
/// Runs the demo bank with a database of its own, created for one test, and a CashBridge played by a stub.
/// </summary>
[Collection<SharedApi>]
[Trait("Category", "Integration")]
public abstract class BankTest(PostgresFixture postgres) : IAsyncLifetime
{
    protected const string ApiKey = "test-api-key";
    protected const string Pin = "4821";
    protected const string QrPrefix = "https://cashbridge.test/s#";

    private readonly string _database = $"bank_{Guid.CreateVersion7():n}";

    private protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    private protected RecordingLoggerProvider Logs { get; } = new();

    private protected CashBridgeStub CashBridge { get; } = new();

    /// <summary>The handlers that the bank would use without the stub.</summary>
    private protected ConcurrentDictionary<string, HttpMessageHandler> RealHandlers { get; } = new();

    private protected WebApplicationFactory<ProviderSimulator::Program> Bank { get; private set; } = null!;

    /// <summary>Whether a person may cause failures.</summary>
    private protected virtual bool AllowsFailures => false;

    private protected BankFailures Prepared => Bank.Services.GetRequiredService<BankFailures>();

    private protected PaymentService Payments => Bank.Services.GetRequiredService<PaymentService>();

    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public virtual async ValueTask InitializeAsync()
    {
        await ExecuteAsync($"CREATE DATABASE {_database}");
        var connection = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = _database };
        Bank = new WebApplicationFactory<ProviderSimulator::Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Bank", connection.ConnectionString);
            host.UseSetting("Bank:ApiKey", ApiKey);
            host.UseSetting("Demo:Failures", AllowsFailures ? "true" : "false");
            host.UseSetting("CashBridge:BaseAddress", "https://api.cashbridge.test");
            host.UseSetting("CashBridge:QrPrefix", QrPrefix);
            host.UseSetting("CashBridge:ClientId", "bank");
            host.UseSetting("CashBridge:ClientSecret", CashBridgeStub.ClientSecret);
            host.ConfigureTestServices(services =>
            {
                services.AddLogging(logging => logging.AddProvider(Logs).AddFilter<RecordingLoggerProvider>("", LogLevel.Trace));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(builder =>
                    {
                        RealHandlers[builder.Name!] = builder.PrimaryHandler;
                        builder.PrimaryHandler = CashBridge;
                    }));
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        await Bank.DisposeAsync();
        await DropDatabaseAsync();
        CashBridge.Dispose();
        Logs.Dispose();
        GC.SuppressFinalize(this);
    }

    protected Task DropDatabaseAsync() => ExecuteAsync($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)");

    private protected async Task<Guid> OpenAccountAsync(long balance, string currency = "PLN")
    {
        var account = Account.Open("Test account", balance, currency, Pin);
        await using var db = await OpenDbAsync();
        db.Add(account);
        await db.SaveChangesAsync(CancellationToken);

        return account.Id;
    }

    private protected async Task<AccountView> GetAccountAsync(Guid id) =>
        (await Payments.GetAccountsAsync(CancellationToken)).Single(account => account.Id == id);

    private protected Task<BankDbContext> OpenDbAsync() =>
        Bank.Services.GetRequiredService<IDbContextFactory<BankDbContext>>().CreateDbContextAsync(CancellationToken);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await postgres.OpenConnectionAsync(CancellationToken.None);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
