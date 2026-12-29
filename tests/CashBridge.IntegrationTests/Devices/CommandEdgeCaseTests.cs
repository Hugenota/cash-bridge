using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>Unusual orders of events around a command, and signed data that no correct device sends.</summary>
public sealed class CommandEdgeCaseTests(PostgresFixture postgres) : CommandTest(postgres)
{
    [Fact]
    public async Task OrderAndWithdrawal_atTheSameTime_leaveNothingToClaim()
    {
        for (var round = 0; round < 20; round++)
        {
            var order = NewOrder();

            var ordered = Task.Run(() => CommandsAsync(commands => commands.OrderAsync(order, CancellationToken)), CancellationToken);
            var withdrawn = Task.Run(() => WithdrawAsync(order), CancellationToken);

            await ordered;
            (await withdrawn).ShouldBe(WithdrawalAnswer.Withdrawn);
            using var claim = await ClaimAsync(order.CommandId);
            await ShouldBeRefusedAsync(claim, HttpStatusCode.Conflict, "command_expired");
            (await EventsAsync(order)).ShouldBe(["devices.dispense_withdrawn"]);
        }
    }

    [Fact]
    public async Task SameClaim_sentManyTimesAtOnce_succeedsEveryTimeAndCountsOnce()
    {
        var order = await OrderAsync();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 15).Select(async _ =>
        {
            using var response = await ClaimAsync(order.CommandId);

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.OK);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed"]);
    }

    /// <summary>Not a correct device, but its later true result must still count.</summary>
    [Fact]
    public async Task ResultSentBeforeTheClaim_doesNotBlockTheResultAfterIt()
    {
        var order = await OrderAsync();
        using var early = await ReportAsync(order);
        await ShouldBeRefusedAsync(early, HttpStatusCode.Conflict, "command_not_claimed");

        (await ClaimAsync(order.CommandId)).EnsureSuccessStatusCode();
        using var result = await ReportAsync(order);

        result.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ProofsAsync(order)).ShouldBe([(50_000, false), (50_000, true)]);
        (await EventsAsync(order))[^1].ShouldBe("devices.dispense_reported 50000");
    }

    /// <summary>Cash that left the device must be accounted for, also when the token has ended in the meantime (DEV-8).</summary>
    [Theory]
    [InlineData("device")]
    [InlineData("operator")]
    public async Task ResultAfterSuspension_withNewToken_isAccepted(string suspended)
    {
        var order = await ClaimedOrderAsync();
        var waiting = await OrderAsync();
        using var suspension = await AdminAsync(HttpMethod.Post, suspended == "device"
            ? $"/admin/devices/{Device}/suspend"
            : $"/admin/participants/{Operator.Value}/suspend");
        suspension.EnsureSuccessStatusCode();
        using (var claim = await ClaimAsync(waiting.CommandId))
        {
            claim.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        Api.Clock.Advance(TimeSpan.FromMinutes(11));
        using var response = await ReportAsync(order.CommandId, Entry(order), token: await DeviceTokenAsync(Device, Key));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(order))[^1].ShouldBe("devices.dispense_reported 50000");
    }

    [Fact]
    public async Task KeyReplacedAfterTheClaim_resultNeedsTheNewKey()
    {
        using var newKey = NewKey();
        var order = await ClaimedOrderAsync();
        (await SendAsync(HttpMethod.Put, "/v1/device/key", new { publicKey = PublicPart(newKey) }, Token)).EnsureSuccessStatusCode();
        var token = await DeviceTokenAsync(Device, newKey);

        using var old = await ReportAsync(order.CommandId, Entry(order), Key, token);
        using var current = await ReportAsync(order.CommandId, Entry(order), newKey, token);

        await ShouldBeRefusedAsync(old, HttpStatusCode.BadRequest, "signature_invalid");
        current.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("amount twice")]
    [InlineData("broken name")]
    [InlineData("name twice through an escape")]
    [InlineData("deep")]
    [InlineData("amount too large")]
    [InlineData("amount with fraction")]
    [InlineData("empty currency")]
    [InlineData("null currency")]
    [InlineData("null identifier")]
    [InlineData("byte order mark")]
    [InlineData("two entries")]
    [InlineData("null")]
    public async Task StrangeEntry_signed_isRefusedAndLeavesNoProof(string mistake)
    {
        const string Amount = "{\"minorUnits\":50000,\"currency\":\"PLN\"}";
        var order = await ClaimedOrderAsync();
        var entry = Entry(order).ToJsonString();
        entry.ShouldContain(Amount);
        var bytes = mistake switch
        {
            "amount twice" => Bytes(entry.Replace(Amount, "{\"minorUnits\":0,\"minorUnits\":50000,\"currency\":\"PLN\"}", StringComparison.Ordinal)),
            "broken name" => Bytes(entry.Insert(1, "\"\\ud800\":1,")),
            "name twice through an escape" => Bytes(entry.Insert(1, "\"dispense\\u0064\":{\"minorUnits\":0,\"currency\":\"PLN\"},")),
            "deep" => Bytes(entry.Insert(1, $"\"x\":{new string('[', 500)}{new string(']', 500)},")),
            "amount too large" => Bytes(entry.Replace("50000", "9223372036854775808", StringComparison.Ordinal)),
            "amount with fraction" => Bytes(entry.Replace("50000", "50000.5", StringComparison.Ordinal)),
            "empty currency" => Bytes(entry.Replace("\"PLN\"", "\"\"", StringComparison.Ordinal)),
            "null currency" => Bytes(entry.Replace("\"PLN\"", "null", StringComparison.Ordinal)),
            "null identifier" => Bytes(entry.Replace($"\"{order.CommandId}\"", "null", StringComparison.Ordinal)),
            "byte order mark" => [0xEF, 0xBB, 0xBF, .. Bytes(entry)],
            "two entries" => Bytes(entry + entry),
            _ => Bytes("null"),
        };

        using var response = await ReportAsync(order.CommandId, bytes, Key.SignData(bytes, HashAlgorithmName.SHA256));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "result_invalid");
        (await ProofsAsync(order)).ShouldBeEmpty();
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed"]);

        static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    }

    [Theory]
    [InlineData("""{"entry":null,"signature":"AAAA"}""")]
    [InlineData("""{"entry":"AAAA","signature":null}""")]
    [InlineData("""{"entry":"AAAA"}""")]
    [InlineData("""{"entry":["AAAA"],"signature":"AAAA"}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("")]
    public async Task BrokenRequest_sent_isMistakeOfTheDevice(string body)
    {
        var order = await ClaimedOrderAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/device/commands/{order.CommandId}/result");
        request.Headers.Authorization = new("Bearer", Token);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await Caller.SendAsync(request, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SignatureInAnotherFormat_sent_isRefused()
    {
        var order = await ClaimedOrderAsync();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Entry(order));

        using var response = await ReportAsync(
            order.CommandId, bytes, Key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "signature_invalid");
    }

    [Fact]
    public async Task StoredProof_canBeVerifiedLaterFromTheDatabaseAlone()
    {
        var order = await ClaimedOrderAsync();
        (await ReportAsync(order, 20_000)).EnsureSuccessStatusCode();

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(
            """
            SELECT r.entry, r.signature, k.public_key FROM devices.dispense_results r
            JOIN devices.device_keys k ON k.id = r.key_id WHERE r.command_id = $1
            """, connection);
        command.Parameters.AddWithValue(order.CommandId);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).ShouldBeTrue();
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(reader.GetFieldValue<byte[]>(2), out _);

        key.VerifyData(reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1), HashAlgorithmName.SHA256).ShouldBeTrue();
        Encoding.UTF8.GetString(reader.GetFieldValue<byte[]>(0)).ShouldContain("previousHash");
    }
}
