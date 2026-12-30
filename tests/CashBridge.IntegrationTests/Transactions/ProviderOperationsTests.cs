using System.Collections.Concurrent;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static CashBridge.Providers.Contracts.ProviderOperationResult;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class ProviderOperationsTests(PostgresFixture postgres) : WithdrawalTest(postgres)
{
    private readonly FakeProvider _provider = new(Bank);

    [Theory]
    [InlineData(50_000, "capture 50000 PLN", WithdrawalStatus.Completed)]
    [InlineData(30_000, "capture 30000 PLN", WithdrawalStatus.Completed)]
    [InlineData(0, "release", WithdrawalStatus.Reversed)]
    public async Task Operation_confirmed_finishesTheWithdrawal(long dispensed, string call, WithdrawalStatus expected)
    {
        var id = await CreateDispensedAsync(dispensed);

        (await RunAsync()).ShouldBe(1);
        (await RunAsync()).ShouldBe(0);

        var saved = await LoadAsync(id);
        saved.Status.ShouldBe(expected);
        _provider.Calls.ShouldBe([(saved.ProviderOperationId!.Value, "hold-1", call)]);
    }

    [Theory]
    [InlineData(50_000)]
    [InlineData(0)]
    public async Task Operation_rejected_needsAPerson(long dispensed)
    {
        var id = await CreateDispensedAsync(dispensed);
        _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(new Rejected("hold_expired"));

        await RunAsync();
        Api.Clock.Advance(TimeSpan.FromHours(1));
        await RunAsync();

        var saved = await LoadAsync(id);
        saved.Status.ShouldBe(WithdrawalStatus.ReconciliationRequired);
        saved.History.MaxBy(entry => entry.Sequence)!.Reason.ShouldBe("hold_expired");
        _provider.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Outcome_unknown_repeatsTheSameOperationAfterTheDelay()
    {
        var id = await CreateDispensedAsync(50_000);
        _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(Unknown.Instance);
        await RunAsync();
        (await RunAsync()).ShouldBe(0);
        (await LoadAsync(id)).Status.ShouldBe(WithdrawalStatus.Capturing);
        _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(new Confirmed(Amount));

        Api.Clock.Advance(TimeSpan.FromSeconds(2));
        await RunAsync();

        (await LoadAsync(id)).Status.ShouldBe(WithdrawalStatus.Completed);
        _provider.Calls.Count.ShouldBe(2);
        _provider.Calls.Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ProcessStopped_duringTheCall_repeatsTheSameOperation()
    {
        var id = await CreateDispensedAsync(50_000);
        _provider.Answer = _ => throw new IOException("The process stopped here.");
        await RunAsync();
        var afterStop = await LoadAsync(id);
        afterStop.Status.ShouldBe(WithdrawalStatus.Capturing);
        afterStop.ProviderOperationId.ShouldBe(_provider.Calls.Single().OperationId);
        _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(new Confirmed(Amount));

        Api.Clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();

        (await LoadAsync(id)).Status.ShouldBe(WithdrawalStatus.Completed);
        _provider.Calls.Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Call_running_holdsNoLockAndIsNotMadeByAnotherWorker()
    {
        var id = await CreateDispensedAsync(50_000);
        var otherWorker = -1;
        _provider.Answer = async _ =>
        {
            // Fails at once when the row is locked by an open transaction.
            await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
            await using var command = new NpgsqlCommand("SELECT 1 FROM transactions.withdrawals FOR UPDATE NOWAIT", connection);
            await command.ExecuteNonQueryAsync(CancellationToken);
            _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(new Confirmed(Amount));
            otherWorker = await RunAsync();

            return new Confirmed(Amount);
        };

        await RunAsync();

        otherWorker.ShouldBe(0);
        (await LoadAsync(id)).Status.ShouldBe(WithdrawalStatus.Completed);
    }

    [Fact]
    public async Task SlowCall_overtakenByItsRepetition_changesNothing()
    {
        var id = await CreateDispensedAsync(50_000);
        _provider.Answer = async _ =>
        {
            _provider.Answer = _ => Task.FromResult<ProviderOperationResult>(new Confirmed(Amount));
            Api.Clock.Advance(TimeSpan.FromMinutes(1));
            await RunAsync();

            return Unknown.Instance;
        };

        await RunAsync();

        var saved = await LoadAsync(id);
        saved.Status.ShouldBe(WithdrawalStatus.Completed);
        saved.NextProviderAttemptAt.ShouldBeNull();
        saved.History.Count(entry => entry.Name == "provider_confirmed").ShouldBe(1);
    }

    [Fact]
    public async Task ParallelWorkers_manyWithdrawals_callOnceForEach()
    {
        for (var i = 0; i < 25; i++)
        {
            await CreateDispensedAsync(50_000, $"hold-{i}");
        }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RunAsync()));
        await RunAsync();

        _provider.Calls.Count.ShouldBe(25);
        _provider.Calls.Select(call => call.OperationId).Distinct().Count().ShouldBe(25);
    }

    [Fact]
    public async Task Provider_notConfigured_waitsInsteadOfFailing()
    {
        var id = await CreateDispensedAsync(50_000);

        await new ProviderOperations(
            Services.GetRequiredService<IServiceScopeFactory>(), new FakeProvider(ParticipantId.New()), Api.Clock, NullLogger<ProviderOperations>.Instance)
            .RunDueAsync(CancellationToken);

        var saved = await LoadAsync(id);
        saved.Status.ShouldBe(WithdrawalStatus.Capturing);
        saved.ProviderAttempts.ShouldBe(1);
        _provider.Calls.ShouldBeEmpty();
    }

    private Task<int> RunAsync() => new ProviderOperations(
        Services.GetRequiredService<IServiceScopeFactory>(), _provider, Api.Clock, NullLogger<ProviderOperations>.Instance)
        .RunDueAsync(CancellationToken);

    private sealed class FakeProvider(ParticipantId id) : IProviderGatewayRegistry, IProviderGateway
    {
        public ConcurrentQueue<(Guid OperationId, string Hold, string Call)> Calls { get; } = new();

        public Func<Guid, Task<ProviderOperationResult>> Answer { get; set; } =
            _ => Task.FromResult<ProviderOperationResult>(new Confirmed(null));

        public ProviderCapabilities Capabilities { get; } = new(CanCredit: false);

        public Result<IProviderGateway> Find(ParticipantId provider) =>
            provider == id ? this : new Error("provider_not_configured", "Not configured.");

        public Task<ProviderOperationResult> CaptureAsync(
            Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken)
        {
            Calls.Enqueue((operationId, holdReference, $"capture {amount.MinorUnits} {amount.Currency}"));

            return Answer(operationId);
        }

        public Task<ProviderOperationResult> ReleaseAsync(Guid operationId, string holdReference, CancellationToken cancellationToken)
        {
            Calls.Enqueue((operationId, holdReference, "release"));

            return Answer(operationId);
        }

        public Task<ProviderOperationResult> CreditAsync(
            Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
