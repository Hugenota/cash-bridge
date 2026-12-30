extern alias DeviceSimulator;

using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>The device gives its whole journal to the server, and works only as long as both agree about it.</summary>
public sealed class AtmJournalUploadTests(PostgresFixture postgres) : AtmTest(postgres)
{
    private string JournalFile => Path.Combine(DataDirectory, "journal.db");

    [Fact]
    public async Task Withdrawal_finished_isInTheJournalOfTheServer()
    {
        await StartAsync(withCode: true);
        await WithdrawAsync();

        (await StoredAsync()).ShouldBe(["CassettesLoaded", "ClaimAttempt", "DispenseIntent", "DispenseResult"]);
        (await BreaksAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task LongJournal_waitingForTheConnection_isSentCompletely()
    {
        await StartAsync(withCode: true);
        Network.LosesAnswer = "/journal";
        for (var i = 0; i < 230; i++)
        {
            (await Atm.LoadCassettesAsync(CancellationToken)).ShouldBeTrue();
        }

        await StepAsync();
        Network.LosesAnswer = null;
        await StepAsync();

        (await StoredAsync()).Count.ShouldBe(231);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The old copy is signed correctly, and only the server knows that something has happened since.</summary>
    [Fact]
    public async Task OldCopy_putBack_stopsTheDevice()
    {
        await StartAsync(withCode: true);
        await StopAsync();
        var copy = await File.ReadAllBytesAsync(JournalFile, CancellationToken);
        await StartAsync();
        await WithdrawAsync();
        await StopAsync();
        await File.WriteAllBytesAsync(JournalFile, copy, CancellationToken);

        await StartAsync();

        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.JournalBroken));
        await StepAsync();
        (await BreaksAsync()).ShouldBe(["2 reported_by_device"]);

        // Another restart does not help.
        await RestartAsync();
        View.Reason.ShouldBe(OutOfServiceReason.JournalBroken);
        (await Atm.StartAsync(10_000, CancellationToken)).ShouldBe(StartAnswer.NotPossible);
    }

    [Fact]
    public async Task JournalChangedByHand_isReportedOnce()
    {
        await StartAsync(withCode: true);
        await StopAsync();
        await ChangeJournalByHandAsync();
        await StartAsync();
        await StepAsync();
        await RestartAsync();

        (await BreaksAsync()).ShouldBe(["1 reported_by_device"]);
        View.Reason.ShouldBe(OutOfServiceReason.JournalBroken);
    }

    /// <summary>Until the server has seen the journal, nobody knows whether it is the right one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_withoutAgreementAboutTheJournal_reportsNothingAndServesNobody(bool isRefused)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Network.LosesRequest = "/result";
        await StepAsync();
        await StopAsync();

        Network.Refuses = isRefused ? "/journal" : null;
        Network.LosesRequest = isRefused ? null : "/journal";
        await StartAsync();
        await StepAsync();
        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.NoConnection));
        (await EventsAsync(order)).ShouldBe(["claimed"]);

        (Network.Refuses, Network.LosesRequest) = (null, null);
        await StepAsync();
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The device cannot do anything about it, but it must not go on as if the server had agreed.</summary>
    [Fact]
    public async Task Journal_refused_keepsTheDeviceOutOfService()
    {
        await StartAsync(withCode: true);
        Network.Refuses = "/journal";

        (await Atm.RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), CancellationToken)).ShouldBeNull();
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.OutOfService);
        (await Atm.StartAsync(10_000, CancellationToken)).ShouldBe(StartAnswer.NotPossible);

        await RestartAsync();
        await StepAsync();
        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.NoConnection));

        Network.Refuses = null;
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The database of the server was restored from a backup.</summary>
    [Fact]
    public async Task EntriesLostByTheServer_areSentAgain()
    {
        await StartAsync(withCode: true);
        await WithdrawAsync();
        await ExecuteAsync(
            """
            ALTER TABLE devices.journal_entries DISABLE TRIGGER journal_entries_append_only;
            DELETE FROM devices.journal_entries;
            DELETE FROM devices.device_journals;
            ALTER TABLE devices.journal_entries ENABLE TRIGGER journal_entries_append_only;
            """);

        (await Atm.LoadCassettesAsync(CancellationToken)).ShouldBeTrue();
        await StepAsync();

        (await StoredAsync()).Count.ShouldBe(5);
        (await BreaksAsync()).ShouldBeEmpty();
        await Atm.FinishAsync(CancellationToken);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The way back for a device whose journal is broken: an empty directory and a new code.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceWithEmptyDirectory_registeredAgain_works(bool wasBroken)
    {
        await StartAsync(withCode: true);
        await WithdrawAsync();
        await StopAsync();
        if (wasBroken)
        {
            PassTime(TimeSpan.FromSeconds(1));
            await ChangeJournalByHandAsync();
            await StartAsync();
            await StepAsync();
            (await ReadAsync("SELECT state FROM devices.devices")).ShouldContain("Suspended");
            await StopAsync();
        }

        foreach (var file in Directory.GetFiles(DataDirectory))
        {
            File.Delete(file);
        }

        await AdminDoesAsync(DeviceId, "revoke-key");
        PassTime(TimeSpan.FromSeconds(1));

        await StartAsync(withCode: true);

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        (await StoredAsync()).Count.ShouldBe(5);
        (await BreaksAsync()).ShouldBe([wasBroken ? "1 reported_by_device" : "5 replaced"]);
        (await ReadAsync("SELECT state FROM devices.devices")).ShouldNotContain("Suspended");
    }

    [Fact]
    public async Task IdentityOfAnotherDevice_takenOver_givesItTheWholeJournal()
    {
        await StartAsync(withCode: true);
        await WithdrawAsync();
        await Atm.FinishAsync(CancellationToken);
        await StepAsync();

        (await Atm.RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), CancellationToken)).ShouldBeNull();
        await StepAsync();

        (await StoredAsync()).Count.ShouldBe(8);
        (await BreaksAsync()).ShouldBeEmpty();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The customer may have agreed already, and the command would come to a device that is no longer there.</summary>
    [Fact]
    public async Task CodeOfAnotherDevice_duringSession_isRefused()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();

        (await Atm.RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), CancellationToken)).ShouldBe("unfinished_work");

        await AuthorizeAsync();
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.Dispensed);
    }

    private async Task ChangeJournalByHandAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={JournalFile};Pooling=False");
        await connection.OpenAsync(CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE entries SET signature = randomblob(64)";
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task WithdrawAsync()
    {
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.Dispensed);
        await StepAsync();
    }

    private Task<List<string>> StoredAsync() =>
        ReadAsync("SELECT e.type FROM devices.journal_entries e JOIN devices.device_journals j ON j.id = e.journal_id ORDER BY j.started_at, e.sequence");

    private Task<List<string>> BreaksAsync() => ReadAsync(
        "SELECT (payload ->> 'fromSequence') || ' ' || (payload ->> 'reason') FROM devices.outbox_messages WHERE event_name = 'devices.journal_broken' ORDER BY id");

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
            rows.Add(reader.GetString(0));
        }

        return rows;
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
