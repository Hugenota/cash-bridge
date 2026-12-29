using System.Collections.Concurrent;
using CashBridge.Providers;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.Providers;

/// <summary>Runs the registered gateway against a bank on a real socket, so connections really break.</summary>
public sealed class ProviderGatewayOverHttpTests : IAsyncLifetime
{
    private const string ApiKey = "key-that-must-stay-secret";
    private static readonly Money Amount = new(50_000, Currency.PLN);

    private readonly FakeTimeProvider _clock = new();
    private readonly RecordedLogs _logs = new();
    private DemoBankServer _bank = null!;
    private ServiceProvider? _services;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _bank = await DemoBankServer.StartAsync(CancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _bank.DisposeAsync();
    }

    [Theory]
    [InlineData(BankFault.DropAfterExecution)]
    [InlineData(BankFault.TruncateAnswer)]
    [InlineData(BankFault.ServerErrorAfterExecution)]
    internal async Task AnswerLost_operationPerformed_isConfirmedByQuery(BankFault fault)
    {
        _bank.FailNext(fault);

        var result = await Gateway().CaptureAsync(Guid.CreateVersion7(), "hold-1", Amount, CancellationToken);

        result.ShouldBe(new ProviderOperationResult.Confirmed(Amount));
        _bank.Requests.ShouldBe(["PUT /v1/operations", "GET /v1/operations"]);
        _bank.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    [Fact]
    public async Task ConnectionDropped_operationNotPerformed_isSentAgain()
    {
        _bank.FailNext(BankFault.DropBeforeExecution);

        var result = await Gateway().ReleaseAsync(Guid.CreateVersion7(), "hold-1", CancellationToken);

        result.ShouldBe(new ProviderOperationResult.Confirmed(null));
        _bank.Requests.ShouldBe(["PUT /v1/operations", "GET /v1/operations", "PUT /v1/operations"]);
        _bank.Movements.ShouldBe(["release hold-1"]);
    }

    [Fact]
    public async Task BankHangs_timeLimitPasses_isConfirmedByQuery()
    {
        _bank.FailNext(BankFault.HangAfterExecution);

        var capture = Gateway().CaptureAsync(Guid.CreateVersion7(), "hold-1", Amount, CancellationToken);
        await _bank.Hanging.WaitAsync(CancellationToken);
        capture.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(5));

        (await capture).ShouldBe(new ProviderOperationResult.Confirmed(Amount));
        _bank.Movements.Count.ShouldBe(1);
    }

    [Fact]
    public async Task BankUnreachableAfterExecution_callRepeatedLater_movesFundsOnce()
    {
        var operation = Guid.CreateVersion7();
        _bank.FailNext(BankFault.DropAfterExecution, BankFault.DropBeforeExecution);

        (await Gateway().CaptureAsync(operation, "hold-1", Amount, CancellationToken)).ShouldBe(ProviderOperationResult.Unknown.Instance);
        (await Gateway().CaptureAsync(operation, "hold-1", Amount, CancellationToken))
            .ShouldBe(new ProviderOperationResult.Confirmed(Amount));

        _bank.Movements.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SameOperation_sentConcurrently_movesFundsOnce()
    {
        var operation = Guid.CreateVersion7();
        var gateway = Gateway();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => gateway.CaptureAsync(operation, "hold-1", Amount, CancellationToken)));

        results.ShouldAllBe(result => result == new ProviderOperationResult.Confirmed(Amount));
        _bank.Movements.Count.ShouldBe(1);
    }

    [Fact]
    public async Task OperationId_reusedForAnotherHold_isNeverConfirmed()
    {
        var operation = Guid.CreateVersion7();
        await Gateway().CaptureAsync(operation, "hold-1", Amount, CancellationToken);

        var capture = await Gateway().CaptureAsync(operation, "hold-2", Amount, CancellationToken);

        capture.ShouldBe(ProviderOperationResult.Unknown.Instance);
        _bank.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    [Fact]
    public async Task OperationId_reusedForAnotherRelease_isNeverConfirmed()
    {
        var operation = Guid.CreateVersion7();
        await Gateway().ReleaseAsync(operation, "hold-1", CancellationToken);

        var release = await Gateway().ReleaseAsync(operation, "hold-2", CancellationToken);

        release.ShouldBe(ProviderOperationResult.Unknown.Instance);
        _bank.Movements.ShouldBe(["release hold-1"]);
    }

    [Fact]
    public async Task OperationId_reusedForAnotherType_isNeverConfirmed()
    {
        var operation = Guid.CreateVersion7();
        await Gateway().CaptureAsync(operation, "hold-1", Amount, CancellationToken);

        var credit = await Gateway().CreditAsync(operation, "account-1", Amount, CancellationToken);

        credit.ShouldBe(ProviderOperationResult.Unknown.Instance);
        _bank.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    [Fact]
    public async Task OperationId_reusedAndConflictAnswerLost_isUnknownAndNotSentAgain()
    {
        var operation = Guid.CreateVersion7();
        await Gateway().CaptureAsync(operation, "hold-1", Amount, CancellationToken);
        _bank.Requests.Clear();
        _bank.FailNext(BankFault.DropAfterExecution);

        var result = await Gateway().CaptureAsync(operation, "hold-1", new Money(49_999, Currency.PLN), CancellationToken);

        result.ShouldBe(ProviderOperationResult.Unknown.Instance);
        _bank.Requests.ShouldBe(["PUT /v1/operations", "GET /v1/operations"]);
        _bank.Movements.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("bank-a")]
    [InlineData("bank-a/")]
    public async Task AddressWithPath_configured_keepsThePath(string path)
    {
        await Gateway(path).CaptureAsync(Guid.CreateVersion7(), "hold-1", Amount, CancellationToken);

        _bank.Requests.ShouldBe(["PUT /bank-a/v1/operations"]);
    }

    [Theory]
    [InlineData(BankFault.None)]
    [InlineData(BankFault.Unauthorized)]
    [InlineData(BankFault.DropBeforeExecution)]
    internal async Task Operation_loggedAtEveryLevel_doesNotRevealTheKey(BankFault fault)
    {
        _bank.Always = fault;

        await Gateway().CaptureAsync(Guid.CreateVersion7(), "hold-1", Amount, CancellationToken);

        _logs.Lines.ShouldNotBeEmpty();
        _logs.Lines.ShouldAllBe(line => !line.Contains(ApiKey, StringComparison.Ordinal));
    }

    private IProviderGateway Gateway(string path = "")
    {
        var provider = ParticipantId.From(Guid.Parse("0199d000-0000-7000-8000-000000000001"));
        _services ??= CreateServices(new Dictionary<string, string?>
        {
            [$"Providers:{provider.Value}:Adapter"] = "DemoBank",
            [$"Providers:{provider.Value}:BaseAddress"] = new Uri(_bank.Address, path).ToString(),
            [$"Providers:{provider.Value}:ApiKey"] = ApiKey,
        });

        return _services.GetRequiredService<IProviderGatewayRegistry>().Find(provider).Value;
    }

    private ServiceProvider CreateServices(Dictionary<string, string?> settings)
    {
        var environment = Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development }).Environment;

        return new ServiceCollection()
            .AddSingleton<TimeProvider>(_clock)
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .AddProvidersModule(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), environment)
            .BuildServiceProvider();
    }

    private sealed class RecordedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
    }
}
