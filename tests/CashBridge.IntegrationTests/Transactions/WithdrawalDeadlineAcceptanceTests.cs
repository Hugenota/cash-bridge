using System.Net;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>
/// The end of time as the plan describes it: silence never moves the funds, and one hold pays for one withdrawal. The names
/// in the comments are the numbers of the cases in the failure matrix.
/// </summary>
public sealed class WithdrawalDeadlineAcceptanceTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    // T-06
    [Theory]
    [InlineData("Dispensing", 30_000)]
    [InlineData("DispenseUnknown", 30_000)]
    [InlineData("Dispensing", 0)]
    [InlineData("DispenseUnknown", 0)]
    public async Task ResultAndDeadline_atOneMoment_moveTheFundsOnceAsTheResultSays(string status, long dispensed)
    {
        for (var round = 0; round < 6; round++)
        {
            BankServer.Movements.Clear();
            var order = await ClaimedOrderAsync($"hold-{round}");
            if (status == "DispenseUnknown")
            {
                await EndTimeAsync(order);
                await Deadlines.RunDueAsync(CancellationToken);
            }

            (await StateAsync(order)).ShouldBe(status);
            await EndTimeAsync(order);

            var report = ReportAsync(order, dispensed);
            await Task.WhenAll(report, Deadlines.RunDueAsync(CancellationToken), SettleAsync());
            (await report).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await SettleAsync();

            (await StateAsync(order)).ShouldBe(dispensed == 0 ? "Reversed" : "Completed");
            BankServer.Movements.ShouldBe([dispensed == 0 ? $"release hold-{round}" : $"capture hold-{round} {dispensed} PLN"]);
        }
    }

    // T-07: nobody looked at the deadlines for a day, and the consent had not even reached the device.
    [Fact]
    public async Task PlatformStoppedForADay_startsAgain_releasesOnlyWhatNobodyTook()
    {
        var taken = await ClaimedOrderAsync("hold-taken");
        await MoveToAnotherDeviceAsync(taken.TransactionId.Value);
        var waiting = await StartedAsync();
        (await AuthorizeAsync(waiting, "hold-waiting")).Status.ShouldBe(HttpStatusCode.OK);

        Api.Clock.Advance(TimeSpan.FromDays(1));
        await Deadlines.RunDueAsync(CancellationToken);
        await SettleAsync();

        (await StateAsync(new TransactionId(waiting))).ShouldBe("Reversed");
        (await StateAsync(taken)).ShouldBe("DispenseUnknown");
        BankServer.Movements.ShouldBe(["release hold-waiting"]);
        (await PendingAsync(await DeviceTokenAsync(Device, Key))).ShouldBeEmpty();
    }

    // T-08
    [Fact]
    public async Task ManyDeadlines_atOneMoment_areAllHandled()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            ids.Add(await StartedAsync());
            await MoveToAnotherDeviceAsync(ids[^1]);
        }

        Api.Clock.Advance(TimeSpan.FromSeconds(120));
        await Deadlines.RunDueAsync(CancellationToken);

        (await QueryAsync(context => context.Withdrawals.CountAsync(w => w.Status == WithdrawalStatus.Expired, CancellationToken)))
            .ShouldBe(ids.Count);
    }

    // S-14 and DEV-5 after the time for the report
    [Fact]
    public async Task LateResult_greaterThanTheOrder_leavesTheFundsToAPerson()
    {
        var order = await ClaimedOrderAsync("hold-1");
        await EndTimeAsync(order);
        await Deadlines.RunDueAsync(CancellationToken);

        (await ReportAsync(order, 60_000)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();
        (await ReportAsync(order, 50_000)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await SettleAsync();

        (await StateAsync(order)).ShouldBe("ReconciliationRequired");
        BankServer.Requests.ShouldBeEmpty();
    }

    // P-04, P-05
    [Fact]
    public async Task HoldOfAnotherWithdrawal_refused_changesNothingForBoth()
    {
        var first = await StartedAsync();
        var firstKey = RequestKey();
        var accepted = await AuthorizeAsync(first, "hold-1", firstKey);
        accepted.Status.ShouldBe(HttpStatusCode.OK);
        await MoveToAnotherDeviceAsync(first);
        var second = await StartedAsync();
        var secondKey = RequestKey();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refused = await AuthorizeAsync(second, "hold-1", secondKey);
            (refused.Status, CodeOf(refused)).ShouldBe((HttpStatusCode.Conflict, "hold_already_used"));
        }

        (await StatusAsync(second)).ShouldBe("AwaitingAuthorization");
        var repeated = await AuthorizeAsync(first, "hold-1", firstKey);
        repeated.Status.ShouldBe(HttpStatusCode.OK);
        repeated.Body.GetRawText().ShouldBe(accepted.Body.GetRawText());
        (await QueryAsync(context => context.Set<WithdrawalEvent>()
            .CountAsync(entry => entry.WithdrawalId == new TransactionId(second), CancellationToken))).ShouldBe(0);

        // The bank corrects its mistake.
        (await AuthorizeAsync(second, "hold-2")).Status.ShouldBe(HttpStatusCode.OK);
    }

    // P-04: the first withdrawal has already been paid for.
    [Fact]
    public async Task HoldOfAFinishedWithdrawal_usedAgain_isRefusedBeforeAnyCash()
    {
        var order = await ClaimedOrderAsync("hold-1");
        await ReportAsync(order);
        await SettleAsync();
        (await StateAsync(order)).ShouldBe("Completed");

        var next = await StartedAsync();
        CodeOf(await AuthorizeAsync(next, "hold-1")).ShouldBe("hold_already_used");
        await SettleAsync();

        (await PendingAsync()).ShouldBeEmpty();
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    // API-7
    [Fact]
    public async Task ConsentAndExpiration_atOneMoment_haveOneWinner()
    {
        for (var round = 0; round < 10; round++)
        {
            var id = await StartedAsync();
            await EndTimeAsync(new TransactionId(id));

            var consent = AuthorizeAsync(id, $"hold-{round}");
            await Task.WhenAll(consent, Deadlines.RunDueAsync(CancellationToken));

            var accepted = (await consent).Status == HttpStatusCode.OK;
            (await StateAsync(new TransactionId(id))).ShouldBe(accepted ? "Authorized" : "Expired");
            if (accepted)
            {
                (await StepAsync(id, "cancel")).Status.ShouldBe(HttpStatusCode.OK);
            }

            await SettleAsync();
        }
    }

    private WithdrawalDeadlines Deadlines => Server.Services.GetRequiredService<WithdrawalDeadlines>();

    private Task<ApiAnswer> AuthorizeAsync(Guid id, string hold, string? key = null) =>
        StepAsync(id, "authorize", new { holdReference = hold, amount = Amount }, key: key);

    private async Task<Guid> StartedAsync()
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        opened.Status.ShouldBe(HttpStatusCode.OK, opened.Body.GetRawText());

        return IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);
    }

    private async Task<DispenseOrder> ClaimedOrderAsync(string hold)
    {
        var id = await StartedAsync();
        (await AuthorizeAsync(id, hold)).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        var withdrawal = await LoadAsync(new TransactionId(id));
        (await ClaimAsync(withdrawal.CommandId!.Value)).EnsureSuccessStatusCode();
        await SettleAsync();

        return new DispenseOrder(
            withdrawal.CommandId.Value, withdrawal.Id, withdrawal.DeviceId, withdrawal.Amount, withdrawal.ClaimDeadline!.Value);
    }

    /// <summary>Frees the device for another customer, as if the first one stood at a device of their own.</summary>
    private Task<int> MoveToAnotherDeviceAsync(Guid id) => QueryAsync(context => context.Withdrawals
        .Where(w => w.Id == new TransactionId(id))
        .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeviceId, DeviceId.New()), CancellationToken));

    private Task<int> EndTimeAsync(DispenseOrder order) => EndTimeAsync(order.TransactionId);

    private Task<int> EndTimeAsync(TransactionId id) => QueryAsync(context => context.Withdrawals.Where(w => w.Id == id)
        .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));

    private Task<string> StateAsync(DispenseOrder order) => StateAsync(order.TransactionId);

    /// <summary>Read from the database, because the token of the bank lives shorter than some of these waits.</summary>
    private async Task<string> StateAsync(TransactionId id) => (await LoadAsync(id)).Status.ToString();

    private Task<WithdrawalTransaction> LoadAsync(TransactionId id) => QueryAsync(context =>
        context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == id, CancellationToken));
}
