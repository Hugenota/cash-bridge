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

/// <summary>The server believes a journal only up to the first entry that does not fit.</summary>
public sealed class JournalTests(PostgresFixture postgres) : CommandTest(postgres)
{
    private static readonly string EmptyHash = Convert.ToHexStringLower(SHA256.HashData([]));

    [Fact]
    public async Task Journal_sentInParts_isStoredAsSigned()
    {
        var entries = Chain(5);

        (await PositionAsync(await SendAsync(entries[..2]))).ShouldBe(2);
        (await PositionAsync(await SendAsync([]))).ShouldBe(2);
        (await PositionAsync(await SendAsync(entries[2..]))).ShouldBe(5);

        (await StoredAsync()).ShouldBe(entries.Select(Convert.ToBase64String));
        (await BreaksAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Part_repeatedOrOverlapping_changesNothing()
    {
        var entries = Chain(4);
        (await SendAsync(entries[..3])).Dispose();

        (await PositionAsync(await SendAsync(entries[..2]))).ShouldBe(3);
        (await PositionAsync(await SendAsync(entries[1..]))).ShouldBe(4);

        (await StoredAsync()).Count.ShouldBe(4);
    }

    [Fact]
    public async Task Part_sentManyTimesAtOnce_isStoredOnce()
    {
        var order = await ClaimedOrderAsync();
        var entries = Chain(3, Entry(order));

        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var response = await SendAsync(entries);

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.OK);
        (await StoredAsync()).Count.ShouldBe(4);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 50000"]);
    }

    /// <summary>For the reconciliation: the report was lost, but the journal still tells what happened.</summary>
    [Fact]
    public async Task Result_onlyInTheJournal_countsAsReported()
    {
        var order = await ClaimedOrderAsync();
        (await SendAsync(Chain(2, Entry(order, 20_000)))).EnsureSuccessStatusCode().Dispose();

        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 20000"]);
        (await ProofsAsync(order)).ShouldBe([(20_000, true)]);
        (await PayloadAsync("devices.dispense_reported")).GetProperty("journalSequence").GetInt64().ShouldBe(3);

        using var late = await ReportAsync(order, 20_000);
        late.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(order)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Result_differentFromTheReport_isContradiction()
    {
        var order = await ClaimedOrderAsync();
        (await ReportAsync(order)).Dispose();

        (await SendAsync(Chain(0, Entry(order, 0)))).EnsureSuccessStatusCode().Dispose();

        (await EventsAsync(order)).Last().ShouldBe("devices.dispense_contradicted 0");
        (await ProofsAsync(order)).ShouldBe([(50_000, true), (0, false)]);
    }

    [Fact]
    public async Task Result_ofUnknownCommand_isKeptWithoutBreakingTheJournal()
    {
        var order = NewOrder();

        (await PositionAsync(await SendAsync(Chain(1, Entry(order))))).ShouldBe(2);

        (await EventsAsync(order)).ShouldBeEmpty();
    }

    /// <summary>A device could otherwise settle the withdrawals of all the others.</summary>
    [Fact]
    public async Task Result_ofAnotherDevice_isKeptWithoutCounting()
    {
        var order = await ClaimedOrderAsync();
        using var otherKey = NewKey();
        var other = await RegisteredDeviceAsync(otherKey);
        var entries = Chain(1, Entry(order, 0)).Select(entry => (entry, otherKey.SignData(entry, HashAlgorithmName.SHA256))).ToList();

        (await PositionAsync(await SendSignedAsync(entries, token: await DeviceTokenAsync(other, otherKey)))).ShouldBe(2);

        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed"]);
        (await FindAsync(order.CommandId))!.Entries.ShouldBeEmpty();
        (await BreaksAsync()).ShouldBeEmpty();
        (await ReadAsync("SELECT coalesce(command_id::text, 'none') FROM devices.journal_entries")).ShouldAllBe(command => command == "none");
    }

    [Theory]
    [InlineData("not JSON", 3, "entry_invalid")]
    [InlineData("zero character", 3, "entry_invalid")]
    [InlineData("gap", 3, "sequence_gap")]
    [InlineData("swap", 3, "sequence_gap")]
    [InlineData("chain", 3, "chain_broken")]
    [InlineData("result", 3, "entry_invalid")]
    public async Task EntryThatDoesNotFit_sent_breaksTheJournalFromItsNumber(string how, long from, string reason)
    {
        var entries = Chain(5);
        var signed = entries.Select(entry => (Entry: entry, Signature: Sign(entry))).ToList();
        var other = JsonNode.Parse(entries[2])!.AsObject();
        switch (how)
        {
            case "not JSON": signed[2] = Signed(Encoding.UTF8.GetBytes("no")); break;
            case "gap": signed.RemoveAt(2); break;
            case "swap": (signed[2], signed[3]) = (signed[3], signed[2]); break;
            case "chain": other["previousHash"] = EmptyHash; signed[2] = Signed(Bytes(other)); break;
            case "zero character": other["type"] = "Test\0"; signed[2] = Signed(Bytes(other)); break;
            case "result": other["type"] = "DispenseResult"; signed[2] = Signed(Bytes(other)); break;
        }

        using var response = await SendSignedAsync(signed);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await JsonAsync(response);
        problem.GetProperty("code").GetString().ShouldBe("journal_broken");
        problem.GetProperty("brokenFrom").GetInt64().ShouldBe(from);
        problem.GetProperty("reason").GetString().ShouldBe(reason);
        problem.GetProperty("lastSequence").GetInt64().ShouldBe(from - 1);
        (await StoredAsync()).Count.ShouldBe(2);
        (await BreaksAsync()).ShouldBe([$"{from} {reason}"]);

        // It stays broken, also for the right entries, and nobody is told twice.
        await ShouldBeRefusedAsync(await SendAsync(entries[2..]), HttpStatusCode.Conflict, "journal_broken");
        (await BreaksAsync()).Count.ShouldBe(1);
    }

    /// <summary>An old copy was put back, and the device has gone on from there.</summary>
    [Fact]
    public async Task KnownNumber_withOtherContent_breaksTheJournal()
    {
        (await SendAsync(Chain(4))).Dispose();
        var restored = Chain(4);
        restored[3] = Bytes(Header(4, restored[2], "CassettesLoaded"));

        await ShouldBeRefusedAsync(await SendAsync(restored[2..]), HttpStatusCode.Conflict, "journal_broken");

        (await BreaksAsync()).ShouldBe(["4 conflict"]);
    }

    /// <summary>The database of the server may be restored from a backup. Then the device simply sends more.</summary>
    [Fact]
    public async Task PartThatStartsTooFar_sent_isRefusedWithoutBreaking()
    {
        var entries = Chain(4);
        (await SendAsync(entries[..1])).Dispose();

        using (var response = await SendAsync(entries[2..]))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var problem = await JsonAsync(response);
            problem.GetProperty("code").GetString().ShouldBe("journal_gap");
            problem.GetProperty("lastSequence").GetInt64().ShouldBe(1);
        }

        (await PositionAsync(await SendAsync(entries[1..]))).ShouldBe(4);
        (await BreaksAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task DeviceWithoutTrustInItsJournal_saysIt()
    {
        (await SendAsync(Chain(3))).Dispose();

        await ShouldBeRefusedAsync(await SendAsync([], brokenFrom: 2), HttpStatusCode.Conflict, "journal_broken");

        (await BreaksAsync()).ShouldBe(["2 reported_by_device"]);
    }

    [Fact]
    public async Task KeyReplaced_journalGoesOn()
    {
        var order = await OrderAsync();
        var entries = Chain(4);
        (await SendAsync(entries[..2])).Dispose();
        using var newKey = NewKey();
        (await ReplaceKeyAsync(Key, newKey, Token)).EnsureSuccessStatusCode().Dispose();
        var token = await DeviceTokenAsync(Device, newKey);

        var rest = entries[1..].Select(entry => (entry, newKey.SignData(entry, HashAlgorithmName.SHA256))).ToList();
        (await PositionAsync(await SendSignedAsync(rest, token: token))).ShouldBe(4);

        (await BreaksAsync()).ShouldBeEmpty();
        (await FindAsync(order.CommandId))!.IsIntact.ShouldBeTrue();
    }

    /// <summary>The data of the device is gone, so an administrator has registered it again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceRegisteredAgain_mayStartNewJournal(bool wasBroken)
    {
        var order = await OrderAsync();
        (await SendAsync(Chain(3), brokenFrom: wasBroken ? 2 : null)).Dispose();
        using var newKey = NewKey();
        var token = await RegisterAgainAsync(newKey);

        (await PositionAsync(await StartNewJournalAsync(newKey, token))).ShouldBe(1);

        (await StoredAsync()).Count.ShouldBe(4);
        (await BreaksAsync()).ShouldBe([wasBroken ? "2 reported_by_device" : "4 replaced"]);
        (await FindAsync(order.CommandId))!.IsIntact.ShouldBeFalse();
        (await StateAsync()).ShouldBe("Active");
    }

    /// <summary>The device changes its key alone, so nobody has checked why the old journal is gone.</summary>
    [Fact]
    public async Task NewJournal_afterTheDeviceReplacedItsKey_isConflict()
    {
        (await SendAsync(Chain(3))).Dispose();
        Api.Clock.Advance(TimeSpan.FromSeconds(1));
        using var newKey = NewKey();
        (await ReplaceKeyAsync(Key, newKey, Token)).EnsureSuccessStatusCode().Dispose();

        await ShouldBeRefusedAsync(
            await StartNewJournalAsync(newKey, await DeviceTokenAsync(Device, newKey)), HttpStatusCode.Conflict, "journal_broken");

        (await BreaksAsync()).ShouldBe(["1 conflict"]);
        (await StateAsync()).ShouldBe("Suspended");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrokenJournal_suspendsTheDeviceAndLeavesARecord(bool isReportedByDevice)
    {
        var claimed = await ClaimedOrderAsync();
        var waiting = await OrderAsync();
        var entries = Chain(3);
        if (!isReportedByDevice)
        {
            entries.RemoveAt(1);
        }

        await ShouldBeRefusedAsync(
            await SendAsync(isReportedByDevice ? [] : entries, isReportedByDevice ? 1 : null), HttpStatusCode.Conflict, "journal_broken");

        (await StateAsync()).ShouldBe("Suspended");
        (await SuspensionsAsync()).ShouldBe(["server"]);
        // No new work and no new key, but what has already left the device is still accounted for.
        await ShouldBeRefusedAsync(await ClaimAsync(waiting.CommandId), HttpStatusCode.Forbidden, "forbidden");
        using var newKey = NewKey();
        await ShouldBeRefusedAsync(await ReplaceKeyAsync(Key, newKey, Token), HttpStatusCode.Forbidden, "forbidden");
        using var report = await ReportAsync(claimed);
        report.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The device repeats itself, and nothing more is recorded.
        await ShouldBeRefusedAsync(await SendAsync([], 1), HttpStatusCode.Conflict, "journal_broken");
        (await SuspensionsAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task DeviceSuspendedByAdministrator_breakingItsJournal_changesOnlyTheJournal()
    {
        await AdminDoesAsync(Device, "suspend");

        await ShouldBeRefusedAsync(await SendAsync([], 1), HttpStatusCode.Conflict, "journal_broken");

        (await SuspensionsAsync()).ShouldNotContain("server");
        (await BreaksAsync()).Count.ShouldBe(1);
    }

    /// <summary>Otherwise the device would work without any proof of what it pays out.</summary>
    [Fact]
    public async Task DeviceWithBrokenJournal_returnsOnlyAfterRegistration()
    {
        Api.Clock.Advance(TimeSpan.FromSeconds(1));
        (await SendAsync([], 1)).Dispose();

        await ShouldBeRefusedAsync(
            await AdminAsync(HttpMethod.Post, $"/admin/devices/{Device}/activate"), HttpStatusCode.Conflict, "journal_broken");
        (await StateAsync()).ShouldBe("Suspended");

        using var newKey = NewKey();
        var token = await RegisterAgainAsync(newKey);
        await AdminDoesAsync(Device, "suspend");
        await AdminDoesAsync(Device, "activate");
        (await PositionAsync(await StartNewJournalAsync(newKey, token))).ShouldBe(1);
        (await StateAsync()).ShouldBe("Active");
    }

    [Fact]
    public async Task DeviceRegisteredAgain_sendingTheBrokenJournal_isSuspendedAgain()
    {
        var entries = Chain(3);
        (await SendAsync(entries, 2)).Dispose();
        using var newKey = NewKey();
        var token = await RegisterAgainAsync(newKey);

        // Asking for the position does no harm.
        await ShouldBeRefusedAsync(await SendSignedAsync([], token: token), HttpStatusCode.Conflict, "journal_broken");
        (await StateAsync()).ShouldBe("Active");

        var same = entries.Select(entry => (entry, newKey.SignData(entry, HashAlgorithmName.SHA256))).ToList();
        await ShouldBeRefusedAsync(await SendSignedAsync(same, token: token), HttpStatusCode.Conflict, "journal_broken");
        (await StateAsync()).ShouldBe("Suspended");
        (await BreaksAsync()).Count.ShouldBe(1);
    }

    /// <summary>One registration allows one new start. What the device breaks later needs another one.</summary>
    [Fact]
    public async Task JournalBrokenAfterRegistration_cannotStartAgain()
    {
        (await SendAsync(Chain(3))).Dispose();
        using var newKey = NewKey();
        var token = await RegisterAgainAsync(newKey);
        Api.Clock.Advance(TimeSpan.FromSeconds(1));
        (await SendSignedAsync([], 2, token, newKey)).Dispose();

        await ShouldBeRefusedAsync(await StartNewJournalAsync(newKey, token), HttpStatusCode.Conflict, "journal_broken");

        (await StateAsync()).ShouldBe("Suspended");
    }

    /// <summary>
    /// Whoever has only the access token of the device could otherwise put it out of service until somebody registers it again.
    /// </summary>
    [Theory]
    [InlineData("signature of another entry")]
    [InlineData("unknown key")]
    [InlineData("key of another device")]
    public async Task EntryNotSignedByTheDevice_isRefusedWithoutBreaking(string how)
    {
        using var otherKey = NewKey();
        if (how == "key of another device")
        {
            await RegisteredDeviceAsync(otherKey);
        }

        var signed = Chain(3).Select(Signed).ToList();
        var right = signed[2];
        signed[2] = (right.Entry, how == "signature of another entry" ? signed[1].Signature : otherKey.SignData(right.Entry, HashAlgorithmName.SHA256));

        await ShouldBeRefusedAsync(await SendSignedAsync(signed), HttpStatusCode.BadRequest, "signature_invalid");

        (await StoredAsync()).ShouldBeEmpty();
        await ShouldBeUntouchedAsync();
        signed[2] = right;
        (await PositionAsync(await SendSignedAsync(signed))).ShouldBe(3);
    }

    /// <summary>
    /// The broken journal stays the current one until the device starts a new one, and in the meantime a token must not be enough either.
    /// </summary>
    [Theory]
    [InlineData("unknown key", HttpStatusCode.BadRequest, "signature_invalid")]
    [InlineData("previous key", HttpStatusCode.Conflict, "journal_key_replaced")]
    [InlineData("second entry", HttpStatusCode.BadRequest, "signature_invalid")]
    public async Task DeviceRegisteredAgain_entryNotSignedByIt_doesNotSuspend(string how, HttpStatusCode status, string code)
    {
        var entries = Chain(3);
        (await SendAsync(entries, 2)).Dispose();
        using var newKey = NewKey();
        using var otherKey = NewKey();
        var token = await RegisterAgainAsync(newKey);
        var foreign = (entries[1], otherKey.SignData(entries[1], HashAlgorithmName.SHA256));
        List<(byte[], byte[])> signed = how switch
        {
            "previous key" => [Signed(entries[0])],
            "second entry" => [(entries[0], newKey.SignData(entries[0], HashAlgorithmName.SHA256)), foreign],
            _ => [foreign],
        };

        await ShouldBeRefusedAsync(await SendSignedAsync(signed, token: token), status, code);

        (await StateAsync()).ShouldBe("Active");
        (await PositionAsync(await StartNewJournalAsync(newKey, token))).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongSignature_leavesAWarning(bool isReport)
    {
        using var log = new RecordingLoggerProvider();
        Server.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        using var otherKey = NewKey();
        var entry = Chain(1)[0];

        using var response = isReport
            ? await SendSignedAsync([], 1, key: otherKey)
            : await SendSignedAsync([(entry, otherKey.SignData(entry, HashAlgorithmName.SHA256))]);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        log.Messages.ShouldContain(message => message.Contains("not signed by", StringComparison.Ordinal)
            && message.Contains(Device.ToString(), StringComparison.Ordinal));
    }

    /// <summary>The same for the statement of the device that it does not trust its journal.</summary>
    [Theory]
    [InlineData("no signature", "signature_invalid")]
    [InlineData("unknown key", "signature_invalid")]
    [InlineData("previous key", "signature_invalid")]
    [InlineData("other content", "signature_invalid")]
    [InlineData("another device", "journal_request_invalid")]
    [InlineData("entry of the journal", "journal_request_invalid")]
    [InlineData("other statement", "journal_request_invalid")]
    [InlineData("number zero", "journal_request_invalid")]
    public async Task ReportNotSignedByTheDevice_isRefusedWithoutBreaking(string how, string code)
    {
        using var otherKey = NewKey();
        var (key, token) = (Key, Token);
        if (how == "previous key")
        {
            (await ReplaceKeyAsync(Key, otherKey, Token)).EnsureSuccessStatusCode().Dispose();
            token = await DeviceTokenAsync(Device, otherKey);
        }

        var entry = how switch
        {
            "another device" => Report(1, Guid.NewGuid()),
            "entry of the journal" => Chain(1)[0],
            "other statement" => Bytes(new JsonObject { ["type"] = "Test", ["deviceId"] = Device, ["brokenFrom"] = 1 }),
            "number zero" => Report(0),
            _ => Report(1),
        };
        var signature = how switch
        {
            "no signature" => [],
            "unknown key" => otherKey.SignData(entry, HashAlgorithmName.SHA256),
            "other content" => key.SignData(Report(2), HashAlgorithmName.SHA256),
            _ => key.SignData(entry, HashAlgorithmName.SHA256),
        };

        using var response = await SendAsync(
            HttpMethod.Post, "/v1/device/journal", new { entries = Array.Empty<object>(), broken = new { entry, signature } }, token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe(code);
        await ShouldBeUntouchedAsync();
    }

    /// <summary>The field that was used before had no signature.</summary>
    [Fact]
    public async Task UnsignedNumber_sent_breaksNothing()
    {
        (await SendAsync(HttpMethod.Post, "/v1/device/journal", new { entries = Array.Empty<object>(), brokenFrom = 1 }, Token)).Dispose();

        await ShouldBeUntouchedAsync();
    }

    /// <summary>The request was on its way while the device replaced its key.</summary>
    [Fact]
    public async Task PartSignedWithThePreviousKey_isRefusedWithoutBreaking()
    {
        var entries = Chain(3);
        (await SendAsync(entries[..1])).Dispose();
        using var newKey = NewKey();
        (await ReplaceKeyAsync(Key, newKey, Token)).EnsureSuccessStatusCode().Dispose();
        var token = await DeviceTokenAsync(Device, newKey);
        var signed = entries.Select(entry => (entry, newKey.SignData(entry, HashAlgorithmName.SHA256))).ToList();

        await ShouldBeRefusedAsync(
            await SendSignedAsync([signed[1], Signed(entries[2])], token: token), HttpStatusCode.Conflict, "journal_key_replaced");

        (await StoredAsync()).Count.ShouldBe(1);
        (await BreaksAsync()).ShouldBeEmpty();
        (await StateAsync()).ShouldBe("Active");
        (await PositionAsync(await SendSignedAsync(signed[1..], token: token))).ShouldBe(3);
    }

    [Fact]
    public async Task NewJournal_withTheOldKey_isConflict()
    {
        (await SendAsync(Chain(3))).Dispose();

        await ShouldBeRefusedAsync(await SendAsync([Bytes(Header(1, [], "CassettesLoaded"))]), HttpStatusCode.Conflict, "journal_broken");

        (await BreaksAsync()).ShouldBe(["1 conflict"]);
    }

    [Fact]
    public async Task Journal_ofSuspendedDevice_isAccepted()
    {
        await AdminDoesAsync(Device, "suspend");

        (await PositionAsync(await SendAsync(Chain(1)))).ShouldBe(1);
    }

    [Theory]
    [InlineData("{\"entries\":[{\"entry\":\"?\",\"signature\":\"\"}]}", "journal_request_invalid")]
    [InlineData("{\"entries\":[null]}", "journal_request_invalid")]
    [InlineData("{\"entries\":null}", null)]
    [InlineData("{}", null)]
    [InlineData("{\"entries\":[],\"broken\":{\"entry\":\"?\",\"signature\":\"\"}}", "journal_request_invalid")]
    public async Task UnusableRequest_isRefusedWithoutBreaking(string body, string? code)
    {
        using var response = await SendAsync(HttpMethod.Post, "/v1/device/journal", JsonNode.Parse(body), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        if (code is not null)
        {
            (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe(code);
        }

        (await BreaksAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task MoreThanHundredEntries_areRefused()
    {
        var entries = Chain(101);

        await ShouldBeRefusedAsync(await SendAsync(entries), HttpStatusCode.BadRequest, "journal_request_invalid");
        (await PositionAsync(await SendAsync(entries[..100]))).ShouldBe(100);
    }

    [Fact]
    public async Task Command_asked_showsItsEntries()
    {
        var order = await ClaimedOrderAsync();
        var other = NewOrder();
        var result = Entry(order, 20_000);
        result["retracted"] = new JsonObject { ["minorUnits"] = 5_000, ["currency"] = "PLN" };
        (await SendAsync(Chain(0, Step(order, "ClaimAttempt"), Step(other, "ClaimAttempt"), Step(order, "DispenseIntent"), result))).Dispose();

        var journal = (await FindAsync(order.CommandId))!;

        journal.IsIntact.ShouldBeTrue();
        journal.Entries.Select(entry => (entry.Sequence, entry.Type, entry.Dispensed?.MinorUnits, entry.Retracted?.MinorUnits)).ShouldBe(
            [(1, "ClaimAttempt", null, null), (3, "DispenseIntent", null, null), (4, "DispenseResult", 20_000, 5_000)]);
        (await FindAsync(Guid.CreateVersion7())).ShouldBeNull();
    }

    [Theory]
    [InlineData("UPDATE devices.journal_entries SET type = 'x'")]
    [InlineData("DELETE FROM devices.journal_entries")]
    [InlineData("TRUNCATE devices.journal_entries")]
    public async Task StoredEntry_changedInTheDatabase_isProtected(string sql)
    {
        (await SendAsync(Chain(1))).Dispose();
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
#pragma warning disable CA2100 // The text comes from the test data above.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(CancellationToken))).MessageText.ShouldContain("append-only");
    }

    private static JsonObject Header(long sequence, byte[] previous, string type) => new()
    {
        ["sequence"] = sequence,
        ["occurredAt"] = "2026-01-01T12:00:05Z",
        ["previousHash"] = Convert.ToHexStringLower(SHA256.HashData(previous)),
        ["type"] = type,
    };

    private static JsonObject Step(DispenseOrder order, string type)
    {
        var entry = Entry(order);
        entry["type"] = type;

        return entry;
    }

    private static byte[] Bytes(JsonObject entry) => JsonSerializer.SerializeToUtf8Bytes(entry);

    /// <summary>A right journal: some entries without meaning, then the given ones.</summary>
    private List<byte[]> Chain(int count, params JsonObject[] last)
    {
        var chain = new List<byte[]>();
        foreach (var entry in Enumerable.Range(0, count).Select(_ => Header(0, [], "Test")).Concat(last))
        {
            entry["sequence"] = chain.Count + 1;
            entry["previousHash"] = Convert.ToHexStringLower(SHA256.HashData(chain.LastOrDefault() ?? []));
            entry["deviceId"] ??= Device;
            chain.Add(Bytes(entry));
        }

        return chain;
    }

    private byte[] Sign(byte[] entry) => Key.SignData(entry, HashAlgorithmName.SHA256);

    private (byte[] Entry, byte[] Signature) Signed(byte[] entry) => (entry, Sign(entry));

    private Task<HttpResponseMessage> SendAsync(IEnumerable<byte[]> entries, long? brokenFrom = null) =>
        SendSignedAsync([.. entries.Select(Signed)], brokenFrom);

    private Task<HttpResponseMessage> SendSignedAsync(
        List<(byte[] Entry, byte[] Signature)> entries, long? brokenFrom = null, string? token = null, ECDsa? key = null)
    {
        var report = brokenFrom is { } from ? Report(from) : null;

        return SendAsync(
            HttpMethod.Post,
            "/v1/device/journal",
            new
            {
                entries = entries.Select(entry => new { entry = entry.Entry, signature = entry.Signature }),
                broken = report is null ? null : new { entry = report, signature = (key ?? Key).SignData(report, HashAlgorithmName.SHA256) },
            },
            token ?? Token);
    }

    private byte[] Report(long from, Guid? device = null) =>
        Bytes(new JsonObject { ["type"] = "JournalBroken", ["deviceId"] = device ?? Device, ["brokenFrom"] = from });

    private async Task ShouldBeUntouchedAsync()
    {
        (await BreaksAsync()).ShouldBeEmpty();
        (await StateAsync()).ShouldBe("Active");
    }

    private static async Task<long> PositionAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));

        return (await JsonAsync(response)).GetProperty("lastSequence").GetInt64();
    }

    private async Task<CommandJournal?> FindAsync(Guid command)
    {
        await using var scope = Server.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IDeviceJournals>().FindAsync(command, CancellationToken);
    }

    /// <summary>An administrator ends the old key and gives a new code. Returns the token of the new key.</summary>
    private async Task<string> RegisterAgainAsync(ECDsa newKey)
    {
        Api.Clock.Advance(TimeSpan.FromSeconds(1));
        await AdminDoesAsync(Device, "revoke-key");
        (await RegisterAsync(await CreateCodeAsync(Device), newKey)).EnsureSuccessStatusCode().Dispose();

        return await DeviceTokenAsync(Device, newKey);
    }

    private Task<HttpResponseMessage> StartNewJournalAsync(ECDsa key, string token)
    {
        var fresh = Bytes(Header(1, [], "CassettesLoaded"));

        return SendSignedAsync([(fresh, key.SignData(fresh, HashAlgorithmName.SHA256))], token: token);
    }

    private async Task<string> StateAsync() => (await ReadAsync($"SELECT state FROM devices.devices WHERE id = '{Device}'")).Single();

    private Task<List<string>> SuspensionsAsync() =>
        ReadAsync($"SELECT actor FROM devices.device_actions WHERE device_id = '{Device}' AND action = 'suspended' ORDER BY id");

    private Task<List<string>> StoredAsync() =>
        ReadAsync("SELECT encode(e.entry, 'base64') FROM devices.journal_entries e JOIN devices.device_journals j ON j.id = e.journal_id ORDER BY j.started_at, e.sequence");

    private Task<List<string>> BreaksAsync() => ReadAsync(
        "SELECT (payload ->> 'fromSequence') || ' ' || (payload ->> 'reason') FROM devices.outbox_messages WHERE event_name = 'devices.journal_broken' ORDER BY id");

    private async Task<JsonElement> PayloadAsync(string name) =>
        JsonDocument.Parse((await ReadAsync($"SELECT payload::text FROM devices.outbox_messages WHERE event_name = '{name}'")).Single()).RootElement;

    private async Task<List<string>> ReadAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
#pragma warning disable CA2100 // Every text is a constant of this class.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var rows = new List<string>();
        while (await reader.ReadAsync(CancellationToken))
        {
            rows.Add(reader.GetString(0).Replace("\n", "", StringComparison.Ordinal));
        }

        return rows;
    }
}
