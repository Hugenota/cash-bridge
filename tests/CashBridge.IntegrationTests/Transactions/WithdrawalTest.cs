using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>Creates withdrawals directly in the database, in any status that a test needs.</summary>
public abstract class WithdrawalTest(PostgresFixture postgres) : ApiTest(postgres)
{
    protected static readonly Money Amount = new(50_000, Currency.PLN);
    private protected static readonly WithdrawalTimes Times = new();
    protected static readonly ParticipantId Bank = ParticipantId.New();

    /// <summary>
    /// The API without its workers for provider operations and deadlines. Moving the clock would wake them up, and they
    /// would take the work away from the test.
    /// </summary>
    protected IServiceProvider Services => field ??= Api.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
    {
        services.Remove(services.Single(service => service.ImplementationType == typeof(ProviderOperationsWorker)));
        services.Remove(services.Single(service => service.ImplementationType == typeof(WithdrawalDeadlinesWorker)));
    })).Services;

    protected DateTimeOffset Now => Api.Clock.GetUtcNow();

    internal async Task<TransactionId> CreateAsync(params Action<WithdrawalTransaction>[] steps)
    {
        var withdrawal = WithdrawalTransaction.From(new SessionClaimed(
            SessionId.New(), TransactionId.New(), DeviceId.New(), Bank, OperationType.Withdrawal, Amount, Now), Times);
        await using (var scope = Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
            context.Add(withdrawal);
            await context.SaveChangesAsync(CancellationToken);
        }

        foreach (var step in steps)
        {
            await ChangeAsync(withdrawal.Id, step);
        }

        return withdrawal.Id;
    }

    internal Task<TransactionId> CreateDispensedAsync(long minorUnits, string hold = "hold-1") => CreateAsync(
        w => w.Authorize(hold, Amount, "bank", Now, Times),
        w => w.StartDispensing("device", Now, Times),
        w => w.ReportDispense(new Money(minorUnits, Currency.PLN), "device", Now));

    /// <summary>One step in its own database transaction, as every endpoint and handler does it.</summary>
    internal async Task ChangeAsync(TransactionId id, Action<WithdrawalTransaction> change)
    {
        await using var scope = Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
        change((await context.FindForUpdateAsync(id, CancellationToken))!);
        await context.SaveChangesAsync(CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }

    internal Task<WithdrawalTransaction> LoadAsync(TransactionId id) =>
        QueryAsync(context => context.Withdrawals.AsNoTracking().Include(w => w.History).SingleAsync(w => w.Id == id, CancellationToken));

    internal async Task<T> QueryAsync<T>(Func<TransactionsDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<TransactionsDbContext>());
    }
}
