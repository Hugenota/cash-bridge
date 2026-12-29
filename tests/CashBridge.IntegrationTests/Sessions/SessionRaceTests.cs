using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.Sessions;

/// <summary>Claims that compete with each other, with a new session, and with failures.</summary>
public sealed class SessionRaceTests(PostgresFixture postgres) : ApiTest(postgres)
{
    private const string CustomerRef = "customer-that-must-stay-private";
    private const string ClaimKey = "key-that-must-stay-private-0001";

    private static readonly DeviceId Device = DeviceId.New();
    private static readonly ParticipantId Bank = ParticipantId.New();
    private static readonly Money Amount = new(50_000, Currency.PLN);

    [Fact]
    public async Task SameClaim_sentManyTimesAtOnce_givesOneTransaction()
    {
        var token = await OpenAsync(Device);

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => ClaimAsync(token, Bank)));

        results.ShouldAllBe(result => result.IsSuccess);
        results.Select(result => result.Value.Id).Distinct().ShouldHaveSingleItem();
        await ShouldHaveWithdrawalsAsync(1);
    }

    [Fact]
    public async Task ManyBanks_claimOneSession_onlyOneGetsIt()
    {
        var token = await OpenAsync(Device);

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => ClaimAsync(token, ParticipantId.New())));

        results.Count(result => result.IsSuccess).ShouldBe(1);
        await ShouldHaveWithdrawalsAsync(1);
    }

    [Fact]
    public async Task NewSession_openedDuringClaim_neverLosesAnAcceptedClaim()
    {
        var accepted = 0;
        for (var i = 0; i < 30; i++)
        {
            var token = await OpenAsync(Device);

            var claim = ClaimAsync(token, Bank);
            var newer = OpenAsync(Device);
            await Task.WhenAll(claim, newer);

            var result = await claim;
            if (result.IsSuccess)
            {
                accepted++;
            }
            else
            {
                result.Error.Code.ShouldBe("session_expired");
            }

            (await CountAsync<SessionsDbContext>(context => context.Sessions.Where(s => s.Status == SessionStatus.Open))).ShouldBe(1);
        }

        (await CountAsync<SessionsDbContext>(context => context.Sessions.Where(s => s.Status == SessionStatus.Claimed))).ShouldBe(accepted);
        await ShouldHaveWithdrawalsAsync(accepted);
    }

    [Fact]
    public async Task Database_disconnectedDuringClaim_sessionCanBeClaimedAgain()
    {
        var token = await OpenAsync(Device);
        await using (var scope = Api.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<SessionsDbContext>();
            await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
            await context.Database.ExecuteSqlAsync($"SELECT 1 FROM sessions.qr_sessions FOR UPDATE", CancellationToken);
            var interrupted = ClaimAsync(token, Bank);
            await DisconnectWaitingAsync();
            await Should.ThrowAsync<Exception>(() => interrupted);
        }

        (await ClaimAsync(token, Bank)).IsSuccess.ShouldBeTrue();
        await ShouldHaveWithdrawalsAsync(1);
    }

    [Fact]
    public async Task ManyDevices_claimedAtOnce_allGetTheirOwnTransaction()
    {
        var tokens = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            tokens.Add(await OpenAsync(DeviceId.New()));
        }

        var results = await Task.WhenAll(tokens.Select(token => ClaimAsync(token, Bank)));

        results.ShouldAllBe(result => result.IsSuccess);
        await ShouldHaveWithdrawalsAsync(40);
    }

    [Fact]
    public async Task WholeClaim_observedAtEveryLevel_revealsNeitherTokenNorCustomerNorKey()
    {
        using var telemetry = new CapturedTelemetry();
        await using var api = Api.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(telemetry).AddFilter<CapturedTelemetry>("", LogLevel.Trace))));

        var first = await OpenAsync(Device, api);
        var second = await OpenAsync(Device, api);
        (await ClaimAsync(first, Bank, api)).IsSuccess.ShouldBeFalse();
        (await ClaimAsync(second, Bank, api)).IsSuccess.ShouldBeTrue();
        (await ClaimAsync(second, ParticipantId.New(), api)).IsSuccess.ShouldBeFalse();
        await ExecuteAsync("ALTER TABLE sessions.qr_sessions ADD CONSTRAINT broken CHECK (status <> 'Claimed') NOT VALID");
        try
        {
            var third = await OpenAsync(Device, api);
            await Should.ThrowAsync<Exception>(() => ClaimAsync(third, Bank, api));
            telemetry.ShouldNotContain(first, second, third, CustomerRef, ClaimKey);
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE sessions.qr_sessions DROP CONSTRAINT broken");
        }

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(string_agg(w::text, ' '), '') || (SELECT string_agg(o::text, ' ') FROM sessions.outbox_messages o) FROM transactions.withdrawals w",
            connection);
        ((string)(await command.ExecuteScalarAsync(CancellationToken))!).ShouldNotContain(CustomerRef);
    }

    private async Task<string> OpenAsync(DeviceId device, WebApplicationFactory<Program>? api = null)
    {
        await using var scope = (api ?? Api).Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(device, OperationType.Withdrawal, Amount, CancellationToken);

        return opened.Value.QrContent[ApiFactory.QrPrefix.Length..];
    }

    /// <summary>Claims inside a transaction, as an idempotent endpoint does.</summary>
    private static async Task<Result<WithdrawalTransaction>> ClaimAsync(WebApplicationFactory<Program> api, string token, ParticipantId provider)
    {
        await using var scope = api.Services.CreateAsyncScope();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<TransactionsDbContext>()
            .Database.BeginTransactionAsync(CancellationToken);
        var result = await scope.ServiceProvider.GetRequiredService<ClaimedSessions>()
            .ClaimAsync(token, provider, CustomerRef, ClaimKey, CancellationToken);
        await transaction.CommitAsync(CancellationToken);

        return result;
    }

    private Task<Result<WithdrawalTransaction>> ClaimAsync(string token, ParticipantId provider, WebApplicationFactory<Program>? api = null) =>
        ClaimAsync(api ?? Api, token, provider);

    private async Task ShouldHaveWithdrawalsAsync(int count)
    {
        var dispatcher = Api.Services.GetRequiredService<OutboxDispatcher<SessionsDbContext>>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (await CountAsync<SessionsDbContext>(context =>
            context.Set<OutboxMessage>().Where(message => message.Status != OutboxStatus.Processed)) > 0)
        {
            await dispatcher.DispatchBatchAsync(limit.Token);
        }

        (await CountAsync<TransactionsDbContext>(context => context.Withdrawals)).ShouldBe(count);
    }

    private async Task<int> CountAsync<TContext>(Func<TContext, IQueryable<object>> query)
        where TContext : DbContext
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<TContext>()).CountAsync(CancellationToken);
    }

    private async Task DisconnectWaitingAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        await using var connection = await Postgres.OpenConnectionAsync(limit.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            connection);
        while ((long)(await command.ExecuteScalarAsync(limit.Token))! == 0)
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}
