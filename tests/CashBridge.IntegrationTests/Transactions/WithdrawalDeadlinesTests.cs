using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class WithdrawalDeadlinesTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    private const string Sessions = "/v1/device/sessions";

    [Fact]
    public async Task NoConsent_givenInTime_savesTheExpiration()
    {
        var (id, _) = await ClaimedAsync();

        await WaitAsync(119);
        (await HistoryAsync(id)).ShouldBeEmpty();
        await WaitAsync(1);

        var entry = (await HistoryAsync(id)).ShouldHaveSingleItem();
        (entry.To, entry.Actor).ShouldBe((WithdrawalStatus.Expired, "system"));
        CodeOf(await StepAsync(id, "authorize")).ShouldBe("session_expired");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Command_takenByNobody_isWithdrawnAndTheFundsAreReleased(bool delivered)
    {
        var (id, _) = await AuthorizedAsync("hold-1");
        if (delivered)
        {
            await SettleAsync();
            await WaitAsync(29);
            (await StatusAsync(id)).ShouldBe("Authorized");
            (await PendingAsync()).ShouldHaveSingleItem();
        }

        await WaitAsync(30);

        (await StatusAsync(id)).ShouldBe("Reversed");
        BankServer.Movements.ShouldBe(["release hold-1"]);
        (await ClaimCommandAsync(id)).ShouldBe(HttpStatusCode.Conflict);
        (await OpenAsync()).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Result_missing_neverMovesTheFundsButALateOneDoes()
    {
        var (id, session) = await AuthorizedAsync("hold-1");
        await SettleAsync();
        await ClaimCommandAsync(id);
        await SettleAsync();

        await WaitAsync(89);
        (await StatusAsync(id)).ShouldBe("Dispensing");
        await WaitAsync(1);
        (await StatusAsync(id)).ShouldBe("DispenseUnknown");
        CodeOf(await OpenAsync()).ShouldBe("device_busy");
        CodeOf(await StepAsync(id, "cancel")).ShouldBe("invalid_transition");
        (await SendJsonAsync(HttpMethod.Get, $"{Sessions}/{session}", null, Token, null))
            .Body.GetProperty("status").GetString().ShouldBe("Authorized");

        await WaitAsync(15 * 60);
        (await StatusAsync(id)).ShouldBe("ReconciliationRequired");
        BankServer.Requests.ShouldBeEmpty();

        await ReportAsync(id, 30_000);
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 30000 PLN"]);
        (await HistoryAsync(id)).Select(entry => entry.Name).ShouldBe(
            ["authorized", "dispensing_started", "report_missing", "report_not_found", "dispensed", "provider_confirmed"]);
    }

    /// <summary>The device was in time, and only the message inside the platform is late.</summary>
    [Fact]
    public async Task Command_takenJustBeforeTheDeadline_isNeverWithdrawn()
    {
        var (id, _) = await AuthorizedAsync("hold-1");
        await SettleAsync();
        await ClaimCommandAsync(id);
        // The clock stands still, because moving it would deliver the message.
        await EndTimeAsync(id);
        (await StatusAsync(id)).ShouldBe("Authorized");

        await Server.Services.GetRequiredService<WithdrawalDeadlines>().RunDueAsync(CancellationToken);

        (await StatusAsync(id)).ShouldBe("Dispensing");
        await SettleAsync();
        await ReportAsync(id, 50_000);
        await SettleAsync();
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    [Fact]
    public async Task ParallelClaimAndDeadline_ofOneCommand_neverPayOutAndReleaseTogether()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, _) = await AuthorizedAsync($"hold-{round}");
            await SettleAsync();
            BankServer.Movements.Clear();
            // The deadline of the platform has passed, but the command can still be taken.
            await EndTimeAsync(id);
            var deadlines = Server.Services.GetRequiredService<WithdrawalDeadlines>();

            var claim = ClaimCommandAsync(id);
            await Task.WhenAll(claim, deadlines.RunDueAsync(CancellationToken), deadlines.RunDueAsync(CancellationToken));

            var claimed = await claim == HttpStatusCode.OK;
            if (claimed)
            {
                await ReportAsync(id, 50_000);
            }

            await SettleAsync();
            BankServer.Movements.ShouldBe([claimed ? $"capture hold-{round} 50000 PLN" : $"release hold-{round}"]);
        }
    }

    [Fact]
    public async Task ParallelWorkers_atOneDeadline_makeOneStep()
    {
        var (id, _) = await AuthorizedAsync("hold-1");
        await SettleAsync();
        await ClaimCommandAsync(id);
        await SettleAsync();
        await EndTimeAsync(id);
        var deadlines = Server.Services.GetRequiredService<WithdrawalDeadlines>();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => deadlines.RunDueAsync(CancellationToken)));

        (await StatusAsync(id)).ShouldBe("DispenseUnknown");
    }

    [Fact]
    public async Task OneDeadline_failing_doesNotStopTheOthers()
    {
        var (broken, _) = await ClaimedAsync();
        await StepAsync(broken, "authorize");
        await QueryAsync(context => context.Withdrawals.ExecuteUpdateAsync(
            set => set.SetProperty(w => w.DeviceId, DeviceId.New()).SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow().AddSeconds(-1)), CancellationToken));
        var (id, _) = await ClaimedAsync();
        await EndTimeAsync(id);

        await Server.Services.GetRequiredService<WithdrawalDeadlines>().RunDueAsync(CancellationToken);

        (await StatusAsync(id)).ShouldBe("Expired");
        (await StatusAsync(broken)).ShouldBe("Authorized");
    }

    [Fact]
    public async Task OneHold_givenForManyWithdrawalsAtOnce_paysForOne()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            ids.Add((await ClaimedAsync()).Transaction);
            // Another customer at the same device, as if every one stood at a device of their own.
            await QueryAsync(context => context.Database.ExecuteSqlAsync(
                $"UPDATE transactions.withdrawals SET device_id = gen_random_uuid() WHERE id = {ids[^1]}", CancellationToken));
        }

        var answers = await Task.WhenAll(ids.Select(id => StepAsync(id, "authorize")));

        answers.Count(answer => answer.Status == HttpStatusCode.OK).ShouldBe(1);
        answers.Where(answer => answer.Status != HttpStatusCode.OK)
            .ShouldAllBe(answer => answer.Status == HttpStatusCode.Conflict && CodeOf(answer) == "hold_already_used");
        (await QueryAsync(context => context.Withdrawals.CountAsync(w => w.CommandId != null, CancellationToken))).ShouldBe(1);
        (await QueryAsync(context => context.Set<OutboxMessage>()
            .CountAsync(message => message.EventName == "transactions.withdrawal_authorized", CancellationToken))).ShouldBe(1);
    }

    [Fact]
    public async Task SameHoldName_ofTwoBanks_isNoConflict()
    {
        await AuthorizedAsync("hold-1");
        await StepAsync((await QueryAsync(context => context.Withdrawals.SingleAsync(CancellationToken))).Id.Value, "cancel");
        var other = await TokenAsync(Caller, "other-provider", OtherSecret);
        var opened = await OpenAsync();
        var id = IdOf((await ClaimAsync(TokenOf(opened), other)).Body);

        (await StepAsync(id, "authorize", token: other)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("2.00:00:00")]
    public async Task WrongTime_configured_stopsTheStart(string time)
    {
        using var log = new RecordingLoggerProvider();
        await using var host = Api.WithWebHostBuilder(builder => builder
            .UseSetting("Transactions:Times:Report", time)
            .ConfigureServices(services => services.AddLogging(logging => logging.AddProvider(log))));

        // The application may have ended before the test host asks for its services. Then the exception is another one, so
        // the reason is read from the log.
        Should.Throw<Exception>(() => host.Services);

        log.Messages.ShouldContain(message => message.Contains(nameof(OptionsValidationException), StringComparison.Ordinal)
            && message.Contains("Transactions:Times", StringComparison.Ordinal));
    }

    private static string TokenOf(ApiAnswer opened) => opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..];

    private Task<int> EndTimeAsync(Guid id) => QueryAsync(context => context.Withdrawals.Where(w => w.Id == new TransactionId(id))
        .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));

    private async Task WaitAsync(int seconds)
    {
        Api.Clock.Advance(TimeSpan.FromSeconds(seconds));
        await SettleAsync();
    }

    private Task<ApiAnswer> OpenAsync() =>
        SendJsonAsync(HttpMethod.Post, Sessions, new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());

    private async Task<(Guid Transaction, Guid Session)> ClaimedAsync()
    {
        var opened = await OpenAsync();
        opened.Status.ShouldBe(HttpStatusCode.OK);

        return (IdOf((await ClaimAsync(TokenOf(opened))).Body), opened.Body.GetProperty("sessionId").GetGuid());
    }

    private async Task<(Guid Transaction, Guid Session)> AuthorizedAsync(string hold)
    {
        var claimed = await ClaimedAsync();
        (await StepAsync(claimed.Transaction, "authorize", new { holdReference = hold, amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);

        return claimed;
    }

    private async Task<HttpStatusCode> ClaimCommandAsync(Guid transaction)
    {
        using var response = await ClaimAsync((await LoadAsync(transaction)).CommandId!.Value);

        return response.StatusCode;
    }

    private async Task ReportAsync(Guid transaction, long dispensed)
    {
        // The token lives shorter than some of these waits.
        var token = await DeviceTokenAsync(Device, Key);
        var withdrawal = await LoadAsync(transaction);
        var order = new CashBridge.Devices.Contracts.DispenseOrder(
            withdrawal.CommandId!.Value, withdrawal.Id, withdrawal.DeviceId, withdrawal.Amount, withdrawal.ClaimDeadline!.Value);
        using var response = await ReportAsync(order.CommandId, Entry(order, dispensed), token: token);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>Read from the database, because the token of the bank lives shorter than some of these waits.</summary>
    private new async Task<string> StatusAsync(Guid id) => (await LoadAsync(id)).Status.ToString();

    private Task<WithdrawalTransaction> LoadAsync(Guid id) => QueryAsync(context =>
        context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == new TransactionId(id), CancellationToken));

    private Task<List<WithdrawalEvent>> HistoryAsync(Guid id) => QueryAsync(context => context.Set<WithdrawalEvent>()
        .Where(entry => entry.WithdrawalId == new TransactionId(id)).OrderBy(entry => entry.Sequence).ToListAsync(CancellationToken));
}
