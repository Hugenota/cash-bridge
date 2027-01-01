using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>
/// The journal of the device as a proof, from the request of the device to the money at the bank. The names in the comments
/// are the numbers of the cases in the failure matrix.
/// </summary>
public sealed class JournalAcceptanceTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    // S-01, S-02a, P-01: the clock of the device is a whole day wrong, and the result never came on its own.
    [Theory]
    [InlineData(30_000, "2025-12-31T12:00:00Z", "Completed", "capture hold-1 30000 PLN")]
    [InlineData(30_000, "2026-01-02T12:00:00Z", "Completed", "capture hold-1 30000 PLN")]
    [InlineData(0, "2026-01-02T12:00:00Z", "Reversed", "release hold-1")]
    public async Task ReportLost_journalArrives_settlesTheWithdrawal(long dispensed, string time, string status, string movement)
    {
        var order = await TakenAsync("hold-1");
        var result = Entry(order, dispensed);
        result["occurredAt"] = time;

        (await SendAsync(Chain(Step(order, "ClaimAttempt"), Step(order, "DispenseIntent"), result))).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        (await StatusAsync(order.TransactionId.Value)).ShouldBe(status);
        BankServer.Movements.ShouldBe([movement]);
    }

    // U-02, U-03 and S-01: the report never comes, and the journal comes only after one deadline or after both.
    [Theory]
    [InlineData(1, 30_000, "DispenseUnknown", "Completed", "capture hold-1 30000 PLN")]
    [InlineData(2, 30_000, "ReconciliationRequired", "Completed", "capture hold-1 30000 PLN")]
    [InlineData(1, 0, "DispenseUnknown", "Reversed", "release hold-1")]
    [InlineData(2, 0, "ReconciliationRequired", "Reversed", "release hold-1")]
    public async Task ReportLost_journalArrivesAfterTheDeadline_stillSettlesTheWithdrawal(
        int deadlines, long dispensed, string waiting, string status, string movement)
    {
        var order = await TakenAsync("hold-1");
        for (var deadline = 0; deadline < deadlines; deadline++)
        {
            // Moving the clock would end all tokens.
            await QueryAsync(context => context.Withdrawals.Where(w => w.Id == order.TransactionId)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));
            await SettleAsync();
        }

        (await StatusAsync(order.TransactionId.Value)).ShouldBe(waiting);
        BankServer.Requests.ShouldBeEmpty();

        var entries = Chain(Step(order, "ClaimAttempt"), Step(order, "DispenseIntent"), Entry(order, dispensed));
        (await SendAsync(entries.Take(2))).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        (await StatusAsync(order.TransactionId.Value)).ShouldBe(waiting);

        (await SendAsync(entries)).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        // The report was only late, and says the same.
        (await ReportAsync(order.CommandId, entries[^1], Sign(entries[^1]))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();

        (await StatusAsync(order.TransactionId.Value)).ShouldBe(status);
        BankServer.Movements.ShouldBe([movement]);
    }

    // S-02, S-04: an intent, or no word at all, is no proof.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JournalWithoutResult_arrives_decidesNothing(bool hasIntent)
    {
        var order = await TakenAsync("hold-1");

        (await SendAsync(hasIntent ? Chain(Step(order, "ClaimAttempt"), Step(order, "DispenseIntent")) : Chain(Other(), Other())))
            .Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        (await StatusAsync(order.TransactionId.Value)).ShouldBe("Dispensing");
        BankServer.Requests.ShouldBeEmpty();
    }

    // S-10, S-11
    [Fact]
    public async Task ReportAndJournal_atOneMoment_moveTheFundsOnce()
    {
        var chain = new List<JsonObject>();
        for (var round = 0; round < 6; round++)
        {
            BankServer.Movements.Clear();
            var order = await TakenAsync($"hold-{round}");
            chain.AddRange([Step(order, "ClaimAttempt"), Step(order, "DispenseIntent"), Entry(order)]);
            var entries = Chain([.. chain]);

            var reports = Enumerable.Range(0, 4).Select(async _ =>
            {
                using var response = await ReportAsync(order.CommandId, entries[^1], Sign(entries[^1]));

                return response.StatusCode;
            });
            var journals = Enumerable.Range(0, 4).Select(async _ => (await SendAsync(entries)).Status);
            (await Task.WhenAll(reports.Concat(journals)))
                .ShouldAllBe(status => status == HttpStatusCode.OK || status == HttpStatusCode.NoContent);
            await SettleAsync();

            BankServer.Movements.ShouldBe([$"capture hold-{round} 50000 PLN"]);
            (await ProofsAsync(order)).ShouldBe([(50_000, true)]);
        }
    }

    // S-05, S-06: what came before the wrong entry is a proof, and what comes after it is not.
    [Fact]
    public async Task ResultAfterAWrongEntry_arrives_decidesNothing()
    {
        var order = await TakenAsync("hold-1");
        var entries = Chain(Step(order, "ClaimAttempt"), Step(order, "DispenseIntent"), Entry(order));
        entries[1][^2] ^= 1;

        var answer = await SendAsync(entries);
        (answer.Status, CodeOf(answer)).ShouldBe((HttpStatusCode.Conflict, "journal_broken"));
        // The right entries come too late.
        CodeOf(await SendAsync(Chain(Step(order, "ClaimAttempt"), Step(order, "DispenseIntent"), Entry(order)))).ShouldBe("journal_broken");
        await SettleAsync();

        (await StatusAsync(order.TransactionId.Value)).ShouldBe("Dispensing");
        BankServer.Requests.ShouldBeEmpty();

        // The report on its own is still a signed result.
        (await ReportAsync(order, 50_000)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    // S-03, S-03a
    [Fact]
    public async Task RepeatedClaimAndTheDecisionOfAPerson_atOneMoment_neverPayOutAfterTheDecision()
    {
        for (var round = 0; round < 10; round++)
        {
            var order = await ClaimedOrderAsync();

            var claims = Enumerable.Range(0, 6).Select(async _ =>
            {
                using var response = await ClaimAsync(order.CommandId);

                return response.StatusCode;
            }).ToList();
            await CommandsAsync(commands => commands.CloseAsync(order.CommandId, CancellationToken));
            using var after = await ClaimAsync(order.CommandId);

            after.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await JsonAsync(after)).GetProperty("code").GetString().ShouldBe("command_expired");
            (await Task.WhenAll(claims)).ShouldAllBe(status => status == HttpStatusCode.OK || status == HttpStatusCode.Conflict);
        }
    }

    // S-20, through both doors
    [Fact]
    public async Task HundredsOfDifferentResults_ofOneCommand_leaveFewProofs()
    {
        var order = await TakenAsync("hold-1");
        for (var amount = 1; amount <= 30; amount++)
        {
            using var response = await ReportAsync(order, amount * 100);
        }

        (await SendAsync(Chain([.. Enumerable.Range(1, 90).Select(amount => Entry(order, amount * 10))]))).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        (await ProofsAsync(order)).Count.ShouldBe(20);
        (await EventsAsync(order)).Count.ShouldBeLessThanOrEqualTo(21);
        BankServer.Movements.ShouldBe(["capture hold-1 100 PLN"]);
    }

    // S-06: a text that the database cannot store. The device must learn it, and nobody may see an internal error.
    [Theory]
    [InlineData("type", "\\u0000", "journal_broken")]
    [InlineData("type", "Dispense\\u0000Result", "journal_broken")]
    [InlineData("type", "\\ud800", "journal_broken")]
    [InlineData("note", "\\u0000", null)]
    public async Task EntryWithStrangeText_sent_breaksTheJournalOrIsStored(string field, string escaped, string? code)
    {
        var entry = Other();
        entry[field] = "MARK";
        var text = Encoding.UTF8.GetString(Chain(entry)[0]).Replace("MARK", escaped, StringComparison.Ordinal);

        var answer = await SendAsync([Encoding.UTF8.GetBytes(text)]);

        answer.Status.ShouldBe(code is null ? HttpStatusCode.OK : HttpStatusCode.Conflict, answer.Body.GetRawText());
        if (code is not null)
        {
            CodeOf(answer).ShouldBe(code);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static JsonObject Other() => new() { ["type"] = "Test", ["occurredAt"] = "2026-01-01T12:00:05Z" };

    private static JsonObject Step(DispenseOrder order, string type)
    {
        var entry = Entry(order);
        entry["type"] = type;

        return entry;
    }

    private List<byte[]> Chain(params JsonObject[] entries)
    {
        var chain = new List<byte[]>();
        foreach (var entry in entries)
        {
            entry["sequence"] = chain.Count + 1;
            entry["previousHash"] = Hash(chain.LastOrDefault() ?? []);
            entry["deviceId"] ??= Device;
            chain.Add(JsonSerializer.SerializeToUtf8Bytes(entry));
        }

        return chain;
    }

    private byte[] Sign(byte[] entry) => Key.SignData(entry, HashAlgorithmName.SHA256);

    private Task<ApiAnswer> SendAsync(IEnumerable<byte[]> entries) => SendJsonAsync(
        HttpMethod.Post, "/v1/device/journal", new { entries = entries.Select(entry => new { entry, signature = Sign(entry) }) }, Token, null);

    /// <summary>A withdrawal whose command the device has taken over.</summary>
    private async Task<DispenseOrder> TakenAsync(string hold)
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        opened.Status.ShouldBe(HttpStatusCode.OK, opened.Body.GetRawText());
        var id = IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);
        (await StepAsync(id, "authorize", new { holdReference = hold, amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        var withdrawal = await QueryAsync(context =>
            context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == new TransactionId(id), CancellationToken));
        (await ClaimAsync(withdrawal.CommandId!.Value)).EnsureSuccessStatusCode();
        await SettleAsync();

        return new DispenseOrder(
            withdrawal.CommandId.Value, withdrawal.Id, withdrawal.DeviceId, withdrawal.Amount, withdrawal.ClaimDeadline!.Value);
    }
}
