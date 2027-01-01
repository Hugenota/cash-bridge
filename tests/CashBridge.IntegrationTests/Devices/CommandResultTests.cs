using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

public sealed class CommandResultTests(PostgresFixture postgres) : CommandTest(postgres)
{
    [Theory]
    [InlineData(50_000)]
    [InlineData(20_000)]
    [InlineData(0)]
    [InlineData(60_000)]
    public async Task FirstResult_reported_isBinding(long dispensed)
    {
        var order = await ClaimedOrderAsync();

        using var response = await ReportAsync(order, dispensed);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", $"devices.dispense_reported {dispensed}"]);
        (await ProofsAsync(order)).ShouldBe([(dispensed, true)]);
    }

    [Theory]
    [InlineData(20_000, 20_000L)]
    [InlineData(50_000, 50_000L)]
    [InlineData(0, null)]
    public async Task Cash_takenBack_isPartOfTheResult(long retracted, long? announced)
    {
        var order = await ClaimedOrderAsync();
        var entry = Entry(order);
        entry["retracted"] = new JsonObject { ["minorUnits"] = retracted, ["currency"] = "PLN" };

        using var response = await ReportAsync(order.CommandId, entry);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RetractedAsync(order)).ShouldBe(announced);
        // The same amount without the cash that came back says something else.
        using var other = await ReportAsync(order);
        other.StatusCode.ShouldBe(announced is null ? HttpStatusCode.NoContent : HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData(50_001, "PLN")]
    [InlineData(-1, "PLN")]
    [InlineData(1, "EUR")]
    public async Task Cash_takenBackWithoutSense_isRefused(long retracted, string currency)
    {
        var order = await ClaimedOrderAsync();
        var entry = Entry(order);
        entry["retracted"] = new JsonObject { ["minorUnits"] = retracted, ["currency"] = currency };

        await ShouldBeRefusedAsync(await ReportAsync(order.CommandId, entry), HttpStatusCode.BadRequest, "result_invalid");
    }

    [Fact]
    public async Task ContradictingResults_withoutEnd_areStoredOnlyAtFirst()
    {
        var order = await ClaimedOrderAsync();
        (await ReportAsync(order)).Dispose();

        for (var amount = 1; amount <= 25; amount++)
        {
            await ShouldBeRefusedAsync(await ReportAsync(order, amount), HttpStatusCode.Conflict, "result_conflict");
        }

        (await ProofsAsync(order)).Count.ShouldBe(20);
        (await EventsAsync(order)).Count.ShouldBe(21);
    }

    [Fact]
    public async Task Result_reportedLongAfterTheDeadline_isAccepted()
    {
        var order = await ClaimedOrderAsync();
        Api.Clock.Advance(TimeSpan.FromDays(3));

        using var response = await ReportAsync(order.CommandId, Entry(order), token: await DeviceTokenAsync(Device, Key));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("2025-12-31T12:00:00Z")]
    [InlineData("2026-01-02T12:00:00Z")]
    public async Task Result_withWrongClockOfTheDevice_isAccepted(string occurredAt)
    {
        var order = await ClaimedOrderAsync();
        var entry = Entry(order);
        entry["occurredAt"] = occurredAt;

        using var response = await ReportAsync(order.CommandId, entry);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task SameResult_repeatedManyTimesAtOnce_countsOnce()
    {
        var order = await ClaimedOrderAsync();

        // Every signature is different, because ECDSA uses a random number.
        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var response = await ReportAsync(order);

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.NoContent);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 50000"]);
        (await ProofsAsync(order)).ShouldBe([(50_000, true)]);
    }

    [Fact]
    public async Task AnotherResult_reported_isKeptAsProofAndChangesNothing()
    {
        using var log = new RecordingLoggerProvider();
        Server.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        var order = await ClaimedOrderAsync();
        (await ReportAsync(order)).Dispose();

        using var contradiction = await ReportAsync(order, dispensed: 0);
        using var repeated = await ReportAsync(order, dispensed: 0);
        using var original = await ReportAsync(order);

        await ShouldBeRefusedAsync(contradiction, HttpStatusCode.Conflict, "result_conflict");
        await ShouldBeRefusedAsync(repeated, HttpStatusCode.Conflict, "result_conflict");
        original.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(order)).ShouldBe(
            ["devices.dispense_claimed", "devices.dispense_reported 50000", "devices.dispense_contradicted 0"]);
        (await ProofsAsync(order)).ShouldBe([(50_000, true), (0, false)]);
        log.Messages.ShouldContain(message => message.Contains(order.CommandId.ToString(), StringComparison.Ordinal)
            && message.Contains("contradicts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TwoDifferentResults_atTheSameTime_oneIsBindingAndTheOtherIsProof()
    {
        for (var round = 0; round < 10; round++)
        {
            var order = await ClaimedOrderAsync();

            var answers = await Task.WhenAll(ReportAsync(order, 50_000), ReportAsync(order, 0));

            answers.Select(answer => answer.StatusCode).ShouldBe([HttpStatusCode.NoContent, HttpStatusCode.Conflict], ignoreOrder: true);
            var proofs = await ProofsAsync(order);
            proofs.Select(proof => proof.Binding).ShouldBe([true, false]);
            (await EventsAsync(order)).Count.ShouldBe(3);
            answers.ToList().ForEach(answer => answer.Dispose());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultOfCommandNeverClaimed_reported_isKeptAsProof(bool withdrawn)
    {
        var order = await OrderAsync();
        if (withdrawn)
        {
            await WithdrawAsync(order);
        }

        using var response = await ReportAsync(order);

        await ShouldBeRefusedAsync(response, HttpStatusCode.Conflict, "command_not_claimed");
        (await ProofsAsync(order)).ShouldBe([(50_000, false)]);
        (await EventsAsync(order))[^1].ShouldBe("devices.dispense_contradicted 50000");
        (await PendingAsync()).Count.ShouldBe(withdrawn ? 0 : 1);
    }

    [Theory]
    [InlineData("sequence", "8")]
    [InlineData("type", "\"DispenseIntent\"")]
    [InlineData("commandId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("transactionId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("deviceId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("dispensed", """{"minorUnits":0,"currency":"PLN"}""")]
    [InlineData("dispensed", """{"minorUnits":50000,"currency":"EUR"}""")]
    [InlineData("occurredAt", "\"2026-01-01T12:00:06Z\"")]
    public async Task AnyFieldChangedAfterSigning_reported_isRefused(string field, string value)
    {
        var order = await ClaimedOrderAsync();
        var signature = Key.SignData(JsonSerializer.SerializeToUtf8Bytes(Entry(order)), HashAlgorithmName.SHA256);
        var changed = Entry(order);
        changed[field] = JsonNode.Parse(value);

        using var response = await ReportAsync(order.CommandId, JsonSerializer.SerializeToUtf8Bytes(changed), signature);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "signature_invalid");
        (await ProofsAsync(order)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("type", "\"DispenseIntent\"")]
    [InlineData("commandId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("transactionId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("deviceId", "\"019b6a00-0000-7000-8000-0000000000ff\"")]
    [InlineData("dispensed", """{"minorUnits":50000,"currency":"EUR"}""")]
    [InlineData("dispensed", """{"minorUnits":-1,"currency":"PLN"}""")]
    [InlineData("dispensed", "null")]
    [InlineData("sequence", "0")]
    [InlineData("occurredAt", "\"yesterday\"")]
    [InlineData("note", "too long")]
    public async Task SignedResultOfSomethingElse_reported_isRefused(string field, string value)
    {
        var order = await ClaimedOrderAsync();
        var entry = Entry(order);
        entry[field] = value == "too long" ? new string('x', 8192) : JsonNode.Parse(value);

        using var response = await ReportAsync(order.CommandId, entry);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "result_invalid");
        (await ProofsAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ResultOfOneCommand_sentForAnother_isRefused()
    {
        var first = await ClaimedOrderAsync();
        var second = await ClaimedOrderAsync();

        using var response = await ReportAsync(second.CommandId, Entry(first));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "result_invalid");
        (await EventsAsync(second)).ShouldBe(["devices.dispense_claimed"]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"sequence":1}""")]
    [InlineData("twice")]
    public async Task UnreadableEntry_signed_isRefused(string text)
    {
        var order = await ClaimedOrderAsync();
        // The same field twice could mean one amount to the server and another to an auditor.
        var bytes = Encoding.UTF8.GetBytes(text == "twice"
            ? Entry(order).ToJsonString().Insert(1, "\"dispensed\":{\"minorUnits\":0,\"currency\":\"PLN\"},")
            : text);

        using var response = await ReportAsync(order.CommandId, bytes, Key.SignData(bytes, HashAlgorithmName.SHA256));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "result_invalid");
    }

    [Fact]
    public async Task ResultSignedWithAnotherKey_reported_isRefused()
    {
        using var stranger = NewKey();
        var order = await ClaimedOrderAsync();

        using var response = await ReportAsync(order.CommandId, Entry(order), stranger);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "signature_invalid");
    }

    [Theory]
    [InlineData("", "AAAA")]
    [InlineData("not base64!", "AAAA")]
    [InlineData("AAAA", "")]
    [InlineData("AAAA", "not base64!")]
    public async Task GarbageInsteadOfResult_sent_isRefused(string entry, string signature)
    {
        var order = await ClaimedOrderAsync();

        using var response = await SendAsync(
            HttpMethod.Post, $"/v1/device/commands/{order.CommandId}/result", new { entry, signature }, Token);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "signature_invalid");
    }

    private async Task<long?> RetractedAsync(DispenseOrder order)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (payload -> 'retracted' ->> 'minorUnits')::bigint FROM devices.outbox_messages
            WHERE event_name = 'devices.dispense_reported' AND payload ->> 'commandId' = $1
            """, connection)
        {
            Parameters = { new() { Value = order.CommandId.ToString() } },
        };

        return await command.ExecuteScalarAsync(CancellationToken) as long?;
    }
}
