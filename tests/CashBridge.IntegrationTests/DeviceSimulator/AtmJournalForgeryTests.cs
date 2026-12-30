extern alias DeviceSimulator;

using System.Security.Cryptography;
using System.Text;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using Microsoft.Data.Sqlite;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>
/// Somebody can write to the data directory but does not have the private key. The device was killed while it was paying out,
/// so the journal has an open intent, and the forger wants it to be forgotten.
/// </summary>
public sealed class AtmJournalForgeryTests(PostgresFixture postgres) : AtmTest(postgres)
{
    private readonly ECDsa _forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    [Fact]
    public async Task IntentRemoved_andTheEndSignedWithAnotherKey_isDetected()
    {
        await KillWhilePayingOutAsync();
        await using (var journal = await OpenJournalAsync())
        {
            await ExecuteAsync(journal, "DELETE FROM entries WHERE sequence = (SELECT max(sequence) FROM entries)");
            await SignEndAsync(journal);
        }

        await ShouldBeBrokenAsync();
    }

    [Fact]
    public async Task WholeJournal_rewrittenWithAnotherKey_isDetected()
    {
        await KillWhilePayingOutAsync();
        await using (var journal = await OpenJournalAsync())
        {
            await ExecuteAsync(journal, "DELETE FROM entries WHERE sequence > 1");
            var first = await FirstEntryAsync(journal);
            await ExecuteAsync(
                journal, "UPDATE entries SET signature = $1, key_id = $2", _forger.SignData(first, HashAlgorithmName.SHA256), ForgerKeyId);
            await SignEndAsync(journal);
        }

        await ShouldBeBrokenAsync();
    }

    [Fact]
    public async Task JournalFile_removed_isDetected()
    {
        await KillWhilePayingOutAsync();
        File.Delete(Path.Combine(DataDirectory, "journal.db"));

        await ShouldBeBrokenAsync();
    }

    /// <summary>The opposite case: a new key of the same device must not look like a forgery.</summary>
    [Fact]
    public async Task Key_replacedByTheDevice_keepsTheJournalValid()
    {
        await StartAsync(withCode: true);
        await AdminDoesAsync(DeviceId, "revoke-key");
        (await Atm.RegisterAsync(await CreateCodeAsync(DeviceId), CancellationToken)).ShouldBeNull();

        await RestartAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        (await Atm.LoadCassettesAsync(CancellationToken)).ShouldBeTrue();

        await RestartAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    private string ForgerKeyId => Convert.ToHexStringLower(SHA256.HashData(_forger.ExportSubjectPublicKeyInfo()));

    private async Task KillWhilePayingOutAsync()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        var dispensing = new TaskCompletionSource();
        Dispenser.Ending = () =>
        {
            dispensing.SetResult();

            return new TaskCompletionSource().Task;
        };
        _ = StepAsync();
        await dispensing.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        await StopAsync();
        Dispenser.PaidOut.ShouldBe(38_000);
    }

    private async Task ShouldBeBrokenAsync()
    {
        await StartAsync();
        await StepAsync();

        (View.Screen, View.Reason).ShouldBe(
            (AtmScreen.OutOfService, OutOfServiceReason.JournalBroken), string.Join('\n', Logs.Messages.TakeLast(5)));
        Dispenser.Calls.ShouldBe(1);
    }

    private async Task<SqliteConnection> OpenJournalAsync()
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(DataDirectory, "journal.db")};Pooling=False");
        await connection.OpenAsync(CancellationToken);

        return connection;
    }

    private async Task SignEndAsync(SqliteConnection journal)
    {
        await using var command = journal.CreateCommand();
        command.CommandText = "SELECT max(sequence) FROM entries";
        var last = (long)(await command.ExecuteScalarAsync(CancellationToken))!;
        await ExecuteAsync(journal, "INSERT INTO public_keys VALUES ($1, $2)", ForgerKeyId, _forger.ExportSubjectPublicKeyInfo());
        await ExecuteAsync(
            journal, "INSERT OR REPLACE INTO head VALUES (1, $1, $2, $3)",
            last, _forger.SignData(Encoding.ASCII.GetBytes($"last entry: {last}"), HashAlgorithmName.SHA256), ForgerKeyId);
    }

    private static async Task<byte[]> FirstEntryAsync(SqliteConnection journal)
    {
        await using var command = journal.CreateCommand();
        command.CommandText = "SELECT bytes FROM entries";

        return (byte[])(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private static async Task ExecuteAsync(SqliteConnection journal, string sql, params object[] values)
    {
        await using var command = journal.CreateCommand();
#pragma warning disable CA2100 // Every text is a constant of this class.
        command.CommandText = sql;
#pragma warning restore CA2100
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue($"${i + 1}", values[i]);
        }

        (await command.ExecuteNonQueryAsync(CancellationToken)).ShouldBeGreaterThan(0);
    }
}
