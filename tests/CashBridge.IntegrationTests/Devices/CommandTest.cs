using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>Adds one registered device that is ready to receive commands.</summary>
public abstract class CommandTest(PostgresFixture postgres) : DeviceTest(postgres), IAsyncLifetime
{
    /// <summary>
    /// A call of a method that the hub does not have. SignalR greets the client before the hub adds the device to its group,
    /// but reads messages only afterwards. So the refusal of this call proves that the bell will be heard.
    /// </summary>
    protected const string HubProbe = """{"type":1,"invocationId":"probe","target":"Probe","arguments":[]}""" + "\u001e";

    protected ECDsa Key { get; } = NewKey();

    protected Guid Device { get; private set; }

    protected string Token { get; private set; } = null!;

    public new async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Device = await RegisteredDeviceAsync(Key);
        Token = await DeviceTokenAsync(Device, Key);
    }

    public new async ValueTask DisposeAsync()
    {
        Key.Dispose();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected DispenseOrder NewOrder(Guid? device = null, long amount = 50_000) => new(
        Guid.CreateVersion7(),
        TransactionId.New(),
        new DeviceId(device ?? Device),
        new Money(amount, Currency.PLN),
        Api.Clock.GetUtcNow().AddSeconds(30));

    protected async Task<DispenseOrder> OrderAsync(Guid? device = null)
    {
        var order = NewOrder(device);
        await CommandsAsync(commands => commands.OrderAsync(order, CancellationToken));

        return order;
    }

    protected async Task<DispenseOrder> ClaimedOrderAsync()
    {
        var order = await OrderAsync();
        using var response = await ClaimAsync(order.CommandId);
        response.EnsureSuccessStatusCode();

        return order;
    }

    protected Task<WithdrawalAnswer> WithdrawAsync(DispenseOrder order) =>
        CommandsAsync(commands => commands.WithdrawAsync(order, CancellationToken));

    protected Task CommandsAsync(Func<IDispenseCommands, Task> use) => CommandsAsync(async commands =>
    {
        await use(commands);

        return true;
    });

    protected async Task<T> CommandsAsync<T>(Func<IDispenseCommands, Task<T>> use)
    {
        await using var scope = Server.Services.CreateAsyncScope();

        return await use(scope.ServiceProvider.GetRequiredService<IDispenseCommands>());
    }

    protected async Task<List<Guid>> PendingAsync(string? token = null)
    {
        using var response = await SendAsync(HttpMethod.Get, "/v1/device/commands/pending", null, token ?? Token);
        response.EnsureSuccessStatusCode();

        return [.. (await JsonAsync(response)).EnumerateArray().Select(command => command.GetProperty("commandId").GetGuid())];
    }

    protected async Task<HttpResponseMessage> ClaimAsync(Guid command, string? token = null, string? key = "attempt-1")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/device/commands/{command}/claim");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Token);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await Caller.SendAsync(request, CancellationToken);
    }

    /// <summary>The entry that the device writes to its journal and signs, right in every detail.</summary>
    protected static JsonObject Entry(DispenseOrder order, long dispensed = 50_000) => new()
    {
        ["sequence"] = 7,
        ["type"] = "DispenseResult",
        ["commandId"] = order.CommandId,
        ["transactionId"] = order.TransactionId.Value,
        ["deviceId"] = order.DeviceId.Value,
        ["dispensed"] = new JsonObject { ["minorUnits"] = dispensed, ["currency"] = "PLN" },
        ["occurredAt"] = "2026-01-01T12:00:05Z",
        ["previousHash"] = "added by the journal, unknown to this endpoint",
    };

    protected Task<HttpResponseMessage> ReportAsync(DispenseOrder order, long dispensed = 50_000) =>
        ReportAsync(order.CommandId, Entry(order, dispensed));

    protected Task<HttpResponseMessage> ReportAsync(Guid command, JsonObject entry, ECDsa? key = null, string? token = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry);

        return ReportAsync(command, bytes, (key ?? Key).SignData(bytes, HashAlgorithmName.SHA256), token);
    }

    protected Task<HttpResponseMessage> ReportAsync(Guid command, byte[] entry, byte[] signature, string? token = null) => SendAsync(
        HttpMethod.Post,
        $"/v1/device/commands/{command}/result",
        new { entry = Convert.ToBase64String(entry), signature = Convert.ToBase64String(signature) },
        token ?? Token);

    /// <summary>What other modules will hear about the command, in the order of saving.</summary>
    protected async Task<List<string>> EventsAsync(DispenseOrder order)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT event_name || coalesce(' ' || (payload -> 'dispensed' ->> 'minorUnits'), '') FROM devices.outbox_messages
            WHERE payload ->> 'commandId' = $1 AND payload ->> 'transactionId' = $2 AND payload ->> 'deviceId' = $3 ORDER BY id
            """, connection)
        {
            Parameters =
            {
                new() { Value = order.CommandId.ToString() },
                new() { Value = order.TransactionId.Value.ToString() },
                new() { Value = order.DeviceId.Value.ToString() },
            },
        };
        var events = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            events.Add(reader.GetString(0));
        }

        return events;
    }

    /// <summary>The stored proofs: dispensed amount and whether the result is binding.</summary>
    protected async Task<List<(long Dispensed, bool Binding)>> ProofsAsync(DispenseOrder order)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT dispensed_minor_units, is_binding FROM devices.dispense_results WHERE command_id = $1 ORDER BY id", connection)
        {
            Parameters = { new() { Value = order.CommandId } },
        };
        var proofs = new List<(long, bool)>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            proofs.Add((reader.GetInt64(0), reader.GetBoolean(1)));
        }

        return proofs;
    }
}
