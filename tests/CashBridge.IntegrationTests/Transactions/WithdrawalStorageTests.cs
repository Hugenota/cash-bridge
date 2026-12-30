using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class WithdrawalStorageTests(PostgresFixture postgres) : WithdrawalTest(postgres)
{
    [Fact]
    public async Task Withdrawal_changedStepByStep_keepsItsWholeHistory()
    {
        var id = await CreateDispensedAsync(30_000);

        var loaded = await LoadAsync(id);

        loaded.Status.ShouldBe(WithdrawalStatus.Capturing);
        loaded.DispensedAmount.ShouldBe(new Money(30_000, Currency.PLN));
        loaded.HoldReference.ShouldBe("hold-1");
        loaded.ProviderOperationId.ShouldNotBeNull();
        loaded.History.OrderBy(entry => entry.Sequence).Select(entry => (entry.Sequence, entry.Name, entry.Actor)).ShouldBe(
            [(1, "authorized", "bank"), (2, "dispensing_started", "device"), (3, "dispensed", "device")]);
    }

    [Theory]
    [InlineData("UPDATE transactions.transaction_events SET actor = 'nobody'")]
    [InlineData("DELETE FROM transactions.transaction_events")]
    [InlineData("TRUNCATE transactions.transaction_events")]
    public async Task History_changedInDatabase_isRefused(string sql)
    {
        await CreateAsync(w => w.Decline("bank", Now));
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(CancellationToken)))
            .MessageText.ShouldContain("append-only");
    }

    [Fact]
    public async Task ParallelSteps_excludingEachOther_haveOneWinnerAndNoFalseEvent()
    {
        for (var round = 0; round < 5; round++)
        {
            var id = await CreateAsync();
            var results = new System.Collections.Concurrent.ConcurrentBag<Result>();

            await Task.WhenAll(Enumerable.Range(0, 30).Select(i => ChangeAsync(id, w => results.Add((i % 3) switch
            {
                0 => w.Authorize($"hold-{round}-{i}", Amount, $"bank-{i}", Now, Times),
                1 => w.Cancel($"bank-{i}", Now),
                _ => w.Decline($"bank-{i}", Now),
            }))));

            results.Count(result => result.IsSuccess).ShouldBe(1);
            results.Where(result => !result.IsSuccess).ShouldAllBe(result => result.Error.Code == "invalid_transition");
            var saved = await LoadAsync(id);
            saved.History.ShouldHaveSingleItem().To.ShouldBe(saved.Status);

            // An announced authorization makes the device dispense, so it must match the saved state exactly.
            var announced = await QueryAsync(context => context.Set<OutboxMessage>()
                .CountAsync(message => EF.Functions.JsonContains(message.Payload, $$"""{"transactionId":"{{id.Value}}"}"""), CancellationToken));
            announced.ShouldBe(saved.Status == WithdrawalStatus.Authorized ? 1 : 0);
        }
    }

    [Fact]
    public async Task Change_madeWithoutTheLock_isRefusedInsteadOfOverwriting()
    {
        var id = await CreateAsync();
        await using var scope = Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        var stale = await context.Withdrawals.SingleAsync(w => w.Id == id, CancellationToken);
        await ChangeAsync(id, w => w.Cancel("bank", Now));

        stale.Authorize("hold-1", Amount, "bank", Now, Times);

        await Should.ThrowAsync<DbUpdateException>(() => context.SaveChangesAsync(CancellationToken));
        (await LoadAsync(id)).Status.ShouldBe(WithdrawalStatus.Cancelled);
        (await QueryAsync(other => other.Set<OutboxMessage>().CountAsync(CancellationToken))).ShouldBe(0);
    }
}
