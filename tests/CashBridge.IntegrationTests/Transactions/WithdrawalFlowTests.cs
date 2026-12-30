using System.Net;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>The whole withdrawal between a bank, the API, and a device.</summary>
public sealed class WithdrawalFlowTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    [Theory]
    [InlineData(50_000, "Capturing", "Completed", "capture hold-1 50000 PLN")]
    [InlineData(30_000, "Capturing", "Completed", "capture hold-1 30000 PLN")]
    [InlineData(0, "Reversing", "Reversed", "release hold-1")]
    [InlineData(50_001, "ReconciliationRequired", "ReconciliationRequired", null)]
    public async Task Dispensed_amount_decidesAboutTheFunds(long dispensed, string next, string final, string? movement)
    {
        var (id, _) = await AuthorizedAsync();
        await SettleAsync();
        var order = await OrderOfAsync(id);
        (await PendingAsync()).ShouldBe([order.CommandId]);

        (await ClaimCommandAsync(order)).ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Dispensing");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            (await ReportStatusAsync(order, dispensed)).ShouldBe(HttpStatusCode.NoContent);
        }

        await SettleAsync();
        (await StatusAsync(id)).ShouldBe(final);
        BankServer.Movements.ShouldBe(movement is null ? [] : [movement]);
        var history = await HistoryAsync(id);
        history.Select(entry => entry.To.ToString()).ShouldBe(next == final
            ? ["Authorized", "Dispensing", final]
            : ["Authorized", "Dispensing", next, final]);
        history[1].Actor.ShouldBe($"device:{Device}");
        history[2].Actor.ShouldBe($"device:{Device}");
    }

    [Fact]
    public async Task Command_given_mayBeClaimedForThirtySecondsAfterTheConsent()
    {
        var consent = Api.Clock.GetUtcNow();
        await AuthorizedAsync();
        await SettleAsync();

        using var response = await SendAsync(HttpMethod.Get, "/v1/device/commands/pending", null, Token);

        (await JsonAsync(response))[0].GetProperty("claimDeadline").GetDateTimeOffset().ShouldBe(consent.AddSeconds(30));
    }

    [Theory]
    [InlineData("bank", false)]
    [InlineData("bank", true)]
    [InlineData("device", false)]
    [InlineData("device", true)]
    public async Task Cancel_afterTheConsent_releasesTheFundsAndTheCommandIsGone(string who, bool delivered)
    {
        var (id, session) = await AuthorizedAsync();
        if (delivered)
        {
            await SettleAsync();
        }

        var cancelled = await CancelAsync(who, id, session);

        cancelled.Status.ShouldBe(HttpStatusCode.OK);
        cancelled.Body.GetProperty("status").GetString().ShouldBe(who == "bank" ? "Reversing" : "Ended");
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Reversed");
        BankServer.Movements.ShouldBe(["release hold-1"]);
        (await PendingAsync()).ShouldBeEmpty();
        (await ClaimCommandAsync(await OrderOfAsync(id))).ShouldBe(HttpStatusCode.Conflict);
        (await HistoryAsync(id))[1].Actor.ShouldBe(who == "bank" ? "client:demo-bank" : $"device:{Device}");
    }

    [Theory]
    [InlineData("bank", false)]
    [InlineData("bank", true)]
    [InlineData("device", false)]
    [InlineData("device", true)]
    public async Task Cancel_afterTheDeviceTookTheCommand_isRefusedAndTheResultCounts(string who, bool delivered)
    {
        var (id, session) = await AuthorizedAsync();
        await SettleAsync();
        var order = await OrderOfAsync(id);
        await ClaimCommandAsync(order);
        if (delivered)
        {
            await SettleAsync();
        }

        var refused = await CancelAsync(who, id, session);

        refused.Status.ShouldBe(HttpStatusCode.Conflict);
        CodeOf(refused).ShouldBe("invalid_transition");
        await ReportStatusAsync(order, 50_000);
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    [Fact]
    public async Task ParallelClaimAndCancel_ofOneCommand_neverPayOutAndReleaseTogether()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, session) = await AuthorizedAsync($"hold-{round}");
            await SettleAsync();
            var order = await OrderOfAsync(id);
            BankServer.Movements.Clear();

            var claim = ClaimCommandAsync(order);
            var cancels = Task.WhenAll(CancelAsync("bank", id, session), CancelAsync("device", id, session));
            await Task.WhenAll(claim, cancels);

            var claimed = await claim == HttpStatusCode.OK;
            if (claimed)
            {
                (await cancels).ShouldAllBe(answer => answer.Status == HttpStatusCode.Conflict);
                await ReportStatusAsync(order, 50_000);
            }

            await SettleAsync();
            (await StatusAsync(id)).ShouldBe(claimed ? "Completed" : "Reversed");
            BankServer.Movements.ShouldBe([claimed ? $"capture hold-{round} 50000 PLN" : $"release hold-{round}"]);
        }
    }

    [Fact]
    public async Task ParallelConsentAndCancelAtTheDevice_neverLeaveAHoldOrACommand()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, session) = await ClaimedAsync();
            BankServer.Movements.Clear();

            var consent = StepAsync(id, "authorize", new { holdReference = $"hold-{round}", amount = Amount });
            var cancel = CancelAsync("device", id, session);
            await Task.WhenAll(consent, cancel);
            await SettleAsync();

            var authorized = (await consent).Status == HttpStatusCode.OK;
            (await cancel).Status.ShouldBe(HttpStatusCode.OK);
            (await StatusAsync(id)).ShouldBe(authorized ? "Reversed" : "Cancelled");
            BankServer.Movements.ShouldBe(authorized ? [$"release hold-{round}"] : []);
            (await PendingAsync()).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task ProcessStopped_afterTheCommandWasTakenBack_stillReleasesTheFunds()
    {
        var (id, _) = await AuthorizedAsync();
        var order = await OrderOfAsync(id);
        await WithdrawAsync(order);

        await SettleAsync();

        (await StatusAsync(id)).ShouldBe("Reversed");
        BankServer.Movements.ShouldBe(["release hold-1"]);
    }

    [Fact]
    public async Task AnotherResult_afterTheFirst_isOnlyEvidence()
    {
        using var log = new RecordingLoggerProvider();
        Server.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        var (id, _) = await AuthorizedAsync();
        await SettleAsync();
        var order = await OrderOfAsync(id);
        await ClaimCommandAsync(order);
        await ReportStatusAsync(order, 50_000);
        await SettleAsync();

        (await ReportStatusAsync(order, 30_000)).ShouldBe(HttpStatusCode.Conflict);
        await SettleAsync();

        (await StatusAsync(id)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
        var evidence = (await HistoryAsync(id))[^1];
        (evidence.Name, evidence.From, evidence.To).ShouldBe(("contradictory_result", WithdrawalStatus.Completed, WithdrawalStatus.Completed));
        evidence.Amount.ShouldBe(new Money(30_000, Currency.PLN));
        log.Messages.ShouldContain(message => message.Contains($"transaction {id}", StringComparison.Ordinal)
            && message.Contains("contradicts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResultWithoutClaim_reported_keepsTheHoldForAPerson()
    {
        var (id, _) = await AuthorizedAsync();
        await SettleAsync();
        var order = await OrderOfAsync(id);

        (await ReportStatusAsync(order, 50_000)).ShouldBe(HttpStatusCode.Conflict);
        await SettleAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(30));
        await SettleAsync();

        (await StatusAsync(id)).ShouldBe("ReconciliationRequired");
        (await HistoryAsync(id))[^1].Name.ShouldBe("contradictory_result");
        BankServer.Movements.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("UPDATE devices.dispense_results SET dispensed_minor_units = 0")]
    [InlineData("DELETE FROM devices.dispense_results")]
    [InlineData("TRUNCATE devices.dispense_results")]
    public async Task SignedResult_stored_cannotBeChanged(string sql)
    {
        var (id, _) = await AuthorizedAsync();
        await SettleAsync();
        var order = await OrderOfAsync(id);
        await ClaimCommandAsync(order);
        await ReportStatusAsync(order, 50_000);
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(CancellationToken)))
            .MessageText.ShouldContain("append-only");

        (await ProofsAsync(order)).ShouldBe([(50_000, true)]);
    }

    private async Task<(Guid Transaction, Guid Session)> AuthorizedAsync(string hold = "hold-1")
    {
        var claimed = await ClaimedAsync();
        (await StepAsync(claimed.Transaction, "authorize", new { holdReference = hold, amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);

        return claimed;
    }

    private async Task<(Guid Transaction, Guid Session)> ClaimedAsync()
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        opened.Status.ShouldBe(HttpStatusCode.OK);
        var id = IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);

        return (id, opened.Body.GetProperty("sessionId").GetGuid());
    }

    private Task<ApiAnswer> CancelAsync(string who, Guid transaction, Guid session) => who == "bank"
        ? StepAsync(transaction, "cancel")
        : SendJsonAsync(HttpMethod.Post, $"/v1/device/sessions/{session}/cancel", null, Token, RequestKey());

    private async Task<DispenseOrder> OrderOfAsync(Guid transaction)
    {
        var withdrawal = await QueryAsync(context =>
            context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == new TransactionId(transaction), CancellationToken));

        return new DispenseOrder(
            withdrawal.CommandId!.Value, withdrawal.Id, withdrawal.DeviceId, withdrawal.Amount, Api.Clock.GetUtcNow().AddSeconds(30));
    }

    private async Task<HttpStatusCode> ClaimCommandAsync(DispenseOrder order)
    {
        using var response = await ClaimAsync(order.CommandId);

        return response.StatusCode;
    }

    private async Task<HttpStatusCode> ReportStatusAsync(DispenseOrder order, long dispensed)
    {
        using var response = await ReportAsync(order, dispensed);

        return response.StatusCode;
    }

    private Task<List<WithdrawalEvent>> HistoryAsync(Guid id) => QueryAsync(context => context.Set<WithdrawalEvent>()
        .Where(entry => entry.WithdrawalId == new TransactionId(id)).OrderBy(entry => entry.Sequence).ToListAsync(CancellationToken));
}
