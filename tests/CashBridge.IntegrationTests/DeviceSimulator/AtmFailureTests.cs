extern alias DeviceSimulator;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using Npgsql;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>Failures caused on purpose. Each test compares the report with the notes that are really gone.</summary>
public sealed class AtmFailureTests(PostgresFixture postgres) : AtmTest(postgres)
{
    private const long Full = 870_000;

    private protected override bool UsesRealDispenser => true;

    [Fact]
    public async Task JamBeforeDispense_reportsThatNothingCameOut()
    {
        await StartAsync(withCode: true);
        await ArmAsync("JamBeforeDispense");

        var order = await WithdrawAsync();

        View.Screen.ShouldBe(AtmScreen.NotDispensed);
        Gone().ShouldBe(0);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 0"]);
    }

    [Theory]
    [InlineData("PartialDispense", 18_000)]
    [InlineData("PartialDispense?amount=25000", 24_000)]
    [InlineData("PartialDispense?amount=1000", 0)]
    [InlineData("PartialDispense?amount=99000000", 38_000)]
    public async Task PartialDispense_reportsWhatCameOut(string failure, long expected)
    {
        await StartAsync(withCode: true);
        await ArmAsync(failure);

        var order = await WithdrawAsync();

        Gone().ShouldBe(expected);
        (await EventsAsync(order)).ShouldBe(["claimed", $"reported {expected}"]);
        View.Cassettes.Total.ShouldBe(Full - expected);
    }

    [Theory]
    [InlineData("CashRetracted", 38_000)]
    [InlineData("CashRetracted?amount=20000", 20_000)]
    public async Task CashRetracted_reportsBothAmounts(string failure, long retracted)
    {
        await StartAsync(withCode: true);
        await ArmAsync(failure);

        var order = await WithdrawAsync();

        View.Screen.ShouldBe(AtmScreen.ResultUnknown);
        (Gone(), Notes("taken-back.json")).ShouldBe((38_000, retracted));
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
        (await RetractedAsync()).ShouldBe(retracted);
        await Atm.FinishAsync(CancellationToken);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);

        (await Atm.LoadCassettesAsync(CancellationToken)).ShouldBeTrue();
        Notes("taken-back.json").ShouldBe(0);
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(38_000)]
    public async Task Process_killedWhileTakingCashBack_isExplainedByCounting(long takenBack)
    {
        await StartAsync(withCode: true);
        await ArmAsync("CashRetracted?amount=4000");
        await WithdrawAsync();
        await Atm.FinishAsync(CancellationToken);
        await StepAsync();
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        // The next result cannot be written, as if the process had ended at that moment.
        await BreakAsync("cassettes.json");
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ResultUnknown);
        // A person finds that both withdrawals are gone, and how much of the second one is in the box next to the first 40.
        await WriteAsync("cassettes.json", new() { [50_000] = 10, [20_000] = 8, [10_000] = 8, [5_000] = 10, [2_000] = 2 });
        await WriteAsync("taken-back.json", takenBack == 10_000
            ? new() { [10_000] = 1, [2_000] = 2 }
            : new() { [20_000] = 1, [10_000] = 1, [2_000] = 6 });

        (await Atm.CountCashAsync(CancellationToken)).ShouldBeTrue();
        await StepAsync();

        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
        (await RetractedAsync()).ShouldBe(takenBack);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(200)]
    public async Task DisconnectAfterDispense_reportsWhenTheConnectionIsBack(int? seconds)
    {
        await StartAsync(withCode: true);
        await ArmAsync("DisconnectAfterDispense" + (seconds is null ? "" : $"?seconds={seconds}"));

        var order = await WithdrawAsync();

        View.Screen.ShouldBe(AtmScreen.Dispensed);
        var status = await SendAsync(HttpMethod.Get, "");
        status.GetProperty("isDisconnected").GetBoolean().ShouldBeTrue();
        // A screen counts down to this moment. Without an end there is nothing to count.
        var until = status.GetProperty("disconnectedUntil");
        (until.ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : until.GetDateTimeOffset())
            .ShouldBe(seconds is null ? null : DeviceClock.GetUtcNow().AddSeconds(200));
        PassTime(TimeSpan.FromSeconds(199));
        await StepAsync();
        View.Reason.ShouldBe(OutOfServiceReason.NoConnection);
        (await EventsAsync(order)).ShouldBe(["claimed"]);

        PassTime(TimeSpan.FromSeconds(1));
        await StepAsync();
        if (seconds is null)
        {
            (await EventsAsync(order)).ShouldBe(["claimed"]);
            await SendAsync(HttpMethod.Delete, "");
        }

        await StepAsync();
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Theory]
    [InlineData("LateResult", 100)]
    [InlineData("LateResult?seconds=30", 30)]
    public async Task LateResult_arrivesAfterItsTime(string failure, int seconds)
    {
        await StartAsync(withCode: true);
        await ArmAsync(failure);

        var order = await WithdrawAsync();
        PassTime(TimeSpan.FromSeconds(seconds - 1));
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed"]);

        PassTime(TimeSpan.FromSeconds(1));
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    [Fact]
    public async Task DuplicateResult_isSentTwiceAndCountsOnce()
    {
        await StartAsync(withCode: true);
        await ArmAsync("DuplicateResult");

        var order = await WithdrawAsync();
        await StepAsync();

        Network.Results.ShouldBe(2);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    [Fact]
    public async Task Failure_meetsOnlyOneWithdrawal()
    {
        await StartAsync(withCode: true);
        await ArmAsync("PartialDispense");
        await ArmAsync("DuplicateResult");
        await WithdrawAsync();
        (await SendAsync(HttpMethod.Get, "")).GetProperty("armed").EnumerateObject().ShouldBeEmpty();
        await Atm.FinishAsync(CancellationToken);
        await StepAsync();

        var next = await WithdrawAsync();

        (await EventsAsync(next)).ShouldBe(["claimed", "reported 38000"]);
        Network.Results.ShouldBe(3);
    }

    [Fact]
    public async Task ArmedFailure_cleared_doesNotHappen()
    {
        await StartAsync(withCode: true);
        await ArmAsync("JamBeforeDispense");
        (await SendAsync(HttpMethod.Get, "")).GetProperty("armed").TryGetProperty("JamBeforeDispense", out _).ShouldBeTrue();
        await SendAsync(HttpMethod.Delete, "");

        await WithdrawAsync();

        Gone().ShouldBe(38_000);
    }

    [Theory]
    [InlineData("Nothing")]
    [InlineData("1")]
    [InlineData("jambeforedispense")]
    [InlineData("LateResult?seconds=0")]
    [InlineData("LateResult?seconds=999999")]
    [InlineData("PartialDispense?amount=-1")]
    [InlineData("PartialDispense?amount=x")]
    public async Task UnknownFailureOrSetting_isRefused(string failure)
    {
        await StartAsync(withCode: true);
        using var browser = CreateBrowser();

        using var response = await browser.PutAsync(new Uri("/failures/" + failure, UriKind.Relative), null, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private async Task<global::CashBridge.Devices.Contracts.DispenseOrder> WithdrawAsync()
    {
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        await StepAsync();

        return order;
    }

    private Task<JsonElement> ArmAsync(string failure) => SendAsync(HttpMethod.Put, "/" + failure);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path)
    {
        using var browser = CreateBrowser();
        using var request = new HttpRequestMessage(method, "/failures" + path);
        using var response = await browser.SendAsync(request, CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
    }

    private long Gone() => Full - Notes("cassettes.json");

    private long Notes(string file) =>
        JsonSerializer.Deserialize<Dictionary<long, int>>(File.ReadAllBytes(Path.Combine(DataDirectory, file)))!.Sum(note => note.Key * note.Value);

    private Task BreakAsync(string file) => File.WriteAllTextAsync(Path.Combine(DataDirectory, file), "broken", CancellationToken);

    private Task WriteAsync(string file, Dictionary<long, int> notes) =>
        File.WriteAllBytesAsync(Path.Combine(DataDirectory, file), JsonSerializer.SerializeToUtf8Bytes(notes), CancellationToken);

    private async Task<long?> RetractedAsync()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (payload -> 'retracted' ->> 'minorUnits')::bigint FROM devices.outbox_messages
            WHERE event_name = 'devices.dispense_reported' ORDER BY id DESC LIMIT 1
            """, connection);

        return await command.ExecuteScalarAsync(CancellationToken) as long?;
    }
}
