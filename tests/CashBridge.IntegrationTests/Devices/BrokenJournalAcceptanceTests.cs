using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>A device whose journal cannot be trusted gets no work, whatever else it does at that moment.</summary>
public sealed class BrokenJournalAcceptanceTests(PostgresFixture postgres) : CommandTest(postgres)
{
    /// <summary>A stolen device could try to get a new key before anybody looks at its journal.</summary>
    [Fact]
    public async Task JournalBrokenWhileTheKeyIsReplaced_neverLeavesTheDeviceAtWork()
    {
        var broken = 0;
        for (var round = 0; round < 12; round++)
        {
            using var key = NewKey();
            using var newKey = NewKey();
            var device = await RegisteredDeviceAsync(key);
            var token = await DeviceTokenAsync(device, key);
            // Only a registration after the break would let the device in again.
            Api.Clock.Advance(TimeSpan.FromSeconds(1));

            // The journal begins with the second entry of nothing, so it is broken as soon as it is read.
            var journal = SendWrongAsync(device, key, token);
            var replacement = ReplaceKeyAsync(key, newKey, token);
            (await journal).Dispose();
            using var replaced = await replacement;

            var (state, isBroken) = await DeviceAsync(device);
            state.ShouldBe(isBroken ? "Suspended" : "Active", $"round {round}");
            broken += isBroken ? 1 : 0;
            if (isBroken)
            {
                using var activated = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/activate");
                activated.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            }
        }

        broken.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task JournalBrokenWhileCommandsAreTaken_stopsEveryLaterClaim()
    {
        var orders = new List<DispenseOrder>();
        for (var i = 0; i < 8; i++)
        {
            orders.Add(await OrderAsync());
        }

        var claims = orders.Take(4).Select(async order =>
        {
            using var response = await ClaimAsync(order.CommandId);

            return response.StatusCode;
        }).ToList();
        using (var refused = await SendWrongAsync(Device, Key, Token))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }

        var early = await Task.WhenAll(claims);
        early.ShouldAllBe(status => status == HttpStatusCode.OK || status == HttpStatusCode.Forbidden);
        foreach (var order in orders.Skip(4))
        {
            using var response = await ClaimAsync(order.CommandId);
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        // Cash that has already come out is still accounted for.
        foreach (var order in orders.Take(4).Where((_, i) => early[i] == HttpStatusCode.OK))
        {
            using var report = await ReportAsync(order);
            report.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await EventsAsync(order)).ShouldContain("devices.dispense_reported 50000");
        }
    }

    /// <summary>A refused batch must leave no trace, or cash would be settled by entries that nobody has stored.</summary>
    [Fact]
    public async Task ResultInABatchWithAWrongSignature_countsOnlyAfterTheRightBatch()
    {
        using var stranger = NewKey();
        var order = await ClaimedOrderAsync();
        var result = Entry(order);
        result["sequence"] = 1;
        result["previousHash"] = Convert.ToHexStringLower(SHA256.HashData([]));
        var first = JsonSerializer.SerializeToUtf8Bytes(result);
        var second = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["sequence"] = 2,
            ["type"] = "Test",
            ["deviceId"] = Device,
            ["occurredAt"] = "2026-01-01T12:00:06Z",
            ["previousHash"] = Convert.ToHexStringLower(SHA256.HashData(first)),
        });

        using (var refused = await SendBatchAsync((first, Key), (second, stranger)))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await ProofsAsync(order)).ShouldBeEmpty();
        (await EventsAsync(order)).ShouldNotContain("devices.dispense_reported 50000");
        (await DeviceAsync(Device)).ShouldBe(("Active", false));

        using var accepted = await SendBatchAsync((first, Key), (second, Key));
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ProofsAsync(order)).ShouldBe([(50_000, true)]);
        (await EventsAsync(order)).Count(name => name == "devices.dispense_reported 50000").ShouldBe(1);
    }

    /// <summary>Somebody with only the token adds a wrong entry to one that would break the journal by itself.</summary>
    [Fact]
    public async Task EntryThatDoesNotFitTogetherWithAWrongSignature_breaksNothingUntilTheDeviceSendsItAlone()
    {
        using var stranger = NewKey();
        var wrong = Encoding.UTF8.GetBytes("not an entry");

        using (var refused = await SendBatchAsync((wrong, Key), (wrong, stranger)))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await DeviceAsync(Device)).ShouldBe(("Active", false));

        using var broken = await SendBatchAsync((wrong, Key));
        broken.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await DeviceAsync(Device)).ShouldBe(("Suspended", true));
    }

    private Task<HttpResponseMessage> SendBatchAsync(params (byte[] Entry, ECDsa Key)[] entries) => SendAsync(
        HttpMethod.Post,
        "/v1/device/journal",
        new { entries = entries.Select(sent => new { entry = sent.Entry, signature = sent.Key.SignData(sent.Entry, HashAlgorithmName.SHA256) }) },
        Token);

    private Task<HttpResponseMessage> SendWrongAsync(Guid device, ECDsa key, string token)
    {
        var entry = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["sequence"] = 1,
            ["type"] = "Test",
            ["deviceId"] = device,
            ["occurredAt"] = "2026-01-01T12:00:05Z",
            ["previousHash"] = "not the hash of nothing",
        });

        return SendAsync(
            HttpMethod.Post, "/v1/device/journal", new { entries = new[] { new { entry, signature = key.SignData(entry, HashAlgorithmName.SHA256) } } }, token);
    }

    private async Task<(string State, bool IsBroken)> DeviceAsync(Guid device)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT state, EXISTS (SELECT 1 FROM devices.device_journals WHERE device_id = $1 AND broken_from IS NOT NULL)
            FROM devices.devices WHERE id = $1
            """, connection)
        {
            Parameters = { new() { Value = device } },
        };
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).ShouldBeTrue();

        return (reader.GetString(0), reader.GetBoolean(1));
    }
}
