using System.Net;
using System.Text.Json;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Transactions;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace CashBridge.IntegrationTests.Reconciliation;

/// <summary>Every unclear withdrawal has exactly one open case, and a clear one has none.</summary>
public sealed class DisputeAcceptanceTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    /// <summary>The last migration before withdrawals could report disputes.</summary>
    private const string BeforeDisputes = "AddTransactionList";

    [Fact]
    public async Task WithdrawalsFromTheOlderVersion_afterTheUpdate_getCasesOnlyWhenStillUnclear()
    {
        var explained = await SilentAsync("hold-1");
        await ReportAndSettleAsync(explained, 50_000);
        var refunded = await SilentAsync("hold-2");
        await ReportAndSettleAsync(refunded, 0);
        var silent = await SilentAsync("hold-3");
        (await StatusAsync(explained.TransactionId.Value)).ShouldBe("Completed");
        (await StatusAsync(refunded.TransactionId.Value)).ShouldBe("Reversed");

        // The older version left the same history, but knew nothing about cases.
        await ExecuteAsync("SET session_replication_role = replica; TRUNCATE reconciliation.cases, reconciliation.case_evidence, reconciliation.proposals");
        try
        {
            await MigrateAsync(BeforeDisputes);
        }
        finally
        {
            await MigrateAsync(null);
        }

        // The migration uses the clock of the database, and the test has its own.
        await ExecuteAsync("UPDATE transactions.outbox_messages SET next_attempt_at = '2026-01-01' WHERE status = 'Pending'");
        await SettleAsync();

        (await OpenCasesAsync()).Select(found => found.GetProperty("transactionId").GetGuid()).ShouldBe([silent.TransactionId.Value]);
    }

    /// <summary>A broken or a hostile device can sign as many different results as it likes.</summary>
    [Fact]
    public async Task ManyContradictoryResults_ofOneCommand_giveOneCaseAndMoveNothingMore()
    {
        var order = await SilentAsync("hold-1");
        await ReportAndSettleAsync(order, 50_000);
        for (var i = 1; i <= 40; i++)
        {
            using var response = await ReportAsync(order.CommandId, Entry(order, i * 100), token: Token);
        }

        await SettleAsync();

        (await OpenCasesAsync()).Count.ShouldBe(1);
        (await StatusAsync(order.TransactionId.Value)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    /// <summary>The device took the command over, and the time for its result has passed.</summary>
    private async Task<DispenseOrder> SilentAsync(string hold)
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        var id = IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);
        (await StepAsync(id, "authorize", new { holdReference = hold, amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        var saved = await QueryAsync(context => context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == new TransactionId(id), CancellationToken));
        using var claimed = await ClaimAsync(saved.CommandId!.Value, Token);
        claimed.StatusCode.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        for (var deadline = 0; deadline < 2; deadline++)
        {
            // Moving the clock would end all tokens.
            await QueryAsync(context => context.Withdrawals.Where(w => w.Id == saved.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));
            await SettleAsync();
        }

        (await StatusAsync(id)).ShouldBe("ReconciliationRequired");

        return new DispenseOrder(saved.CommandId.Value, saved.Id, saved.DeviceId, saved.Amount, saved.ClaimDeadline!.Value);
    }

    private async Task ReportAndSettleAsync(DispenseOrder order, long dispensed)
    {
        using var response = await ReportAsync(order.CommandId, Entry(order, dispensed), token: Token);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();
    }

    private Task<bool> MigrateAsync(string? target) => QueryAsync(async context =>
    {
        await context.GetService<IMigrator>().MigrateAsync(target, CancellationToken);

        return true;
    });

    private async Task<List<JsonElement>> OpenCasesAsync()
    {
        using var response = await AdminAsync(HttpMethod.Get, "/admin/cases?pageSize=100");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return [.. (await JsonAsync(response)).GetProperty("items").EnumerateArray()];
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
#pragma warning disable CA2100 // Every text is a constant of this class.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}
