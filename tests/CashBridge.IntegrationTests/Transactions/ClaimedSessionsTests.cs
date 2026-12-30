using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class ClaimedSessionsTests(PostgresFixture postgres) : ApiTest(postgres)
{
    private static readonly DeviceId Device = DeviceId.New();
    private static readonly ParticipantId Bank = ParticipantId.New();
    private static readonly Money Amount = new(50_000, Currency.PLN);

    [Fact]
    public async Task Claim_accepted_createsWithdrawalAwaitingAuthorization()
    {
        var withdrawal = (await ClaimAsync(await OpenAsync())).Value;

        var stored = (await WithdrawalsAsync()).ShouldHaveSingleItem();
        stored.ShouldBeEquivalentTo(withdrawal);
        stored.DeviceId.ShouldBe(Device);
        stored.ProviderId.ShouldBe(Bank);
        stored.Amount.ShouldBe(Amount);
        stored.Status.ShouldBe(WithdrawalStatus.AwaitingAuthorization);
        stored.ExpiresAt.ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));
    }

    [Fact]
    public async Task Claim_refused_createsNothing()
    {
        (await ClaimAsync("unknown")).Error.Code.ShouldBe("session_not_found");

        (await WithdrawalsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessStopped_betweenClaimAndWithdrawal_eventCreatesIt()
    {
        var token = await OpenAsync();
        await ClaimAsync(token, commit: false);
        (await WithdrawalsAsync()).ShouldBeEmpty();
        var claimedAt = Api.Clock.GetUtcNow();
        Api.Clock.Advance(TimeSpan.FromSeconds(30));

        await DeliverEventsAsync();

        // The deadline counts from the claim, so a late event does not give the customer more time.
        (await WithdrawalsAsync()).ShouldHaveSingleItem().ExpiresAt.ShouldBe(claimedAt.AddSeconds(120));
    }

    [Fact]
    public async Task ProcessStopped_requestRepeated_returnsTheSameWithdrawal()
    {
        var token = await OpenAsync();
        var lost = (await ClaimAsync(token, commit: false)).Value;

        var repeated = (await ClaimAsync(token)).Value;

        repeated.Id.ShouldBe(lost.Id);
        await DeliverEventsAsync();
        (await WithdrawalsAsync()).ShouldHaveSingleItem().Id.ShouldBe(lost.Id);
    }

    [Fact]
    public async Task RequestAndEvent_atTheSameMoment_createOneWithdrawal()
    {
        for (var i = 0; i < 10; i++)
        {
            var token = await OpenAsync();
            await ClaimAsync(token, commit: false);

            await Task.WhenAll(ClaimAsync(token), DispatchAsync());
        }

        await DeliverEventsAsync();
        (await WithdrawalsAsync()).Count.ShouldBe(10);
    }

    private async Task<string> OpenAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(Device, OperationType.Withdrawal, Amount, CancellationToken);

        return opened.Value.QrContent[ApiFactory.QrPrefix.Length..];
    }

    /// <summary>Claims inside a transaction, as an idempotent endpoint does. Without a commit, the process "stops" at the end.</summary>
    private async Task<Result<WithdrawalTransaction>> ClaimAsync(string token, bool commit = true)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<TransactionsDbContext>()
            .Database.BeginTransactionAsync(CancellationToken);
        var result = await scope.ServiceProvider.GetRequiredService<ClaimedSessions>()
            .ClaimAsync(token, Bank, "customer-1", "7d1f0a52-0c55-4a53-9d1c-000000000001", CancellationToken);
        if (commit)
        {
            await transaction.CommitAsync(CancellationToken);
        }

        return result;
    }

    private Task<int> DispatchAsync() =>
        Api.Services.GetRequiredService<OutboxDispatcher<SessionsDbContext>>().DispatchBatchAsync(CancellationToken);

    /// <summary>The worker of the API may be delivering the same event, so an empty batch does not mean that it is done.</summary>
    private async Task DeliverEventsAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var messages = scope.ServiceProvider.GetRequiredService<SessionsDbContext>().Set<OutboxMessage>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (await messages.AnyAsync(message => message.Status != OutboxStatus.Processed, limit.Token))
        {
            await DispatchAsync();
        }
    }

    private async Task<List<WithdrawalTransaction>> WithdrawalsAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<TransactionsDbContext>().Withdrawals.ToListAsync(CancellationToken);
    }
}
