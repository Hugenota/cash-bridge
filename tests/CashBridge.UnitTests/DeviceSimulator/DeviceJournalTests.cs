using System.Security.Cryptography;
using System.Text;
using CashBridge.Simulators.Device.Cash;
using CashBridge.Simulators.Device.Journal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.UnitTests.DeviceSimulator;

public sealed class DeviceJournalTests : IDisposable
{
    private static readonly Guid Command = Guid.CreateVersion7();
    private static readonly Guid Transaction = Guid.CreateVersion7();

    private readonly string _directory = Directory.CreateTempSubdirectory("journal-").FullName;
    private readonly DeviceIdentity _identity = new(Guid.CreateVersion7(), ECDsa.Create(ECCurve.NamedCurves.nistP256));

    private string File => Path.Combine(_directory, "journal.db");

    public void Dispose()
    {
        _identity.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Entries_reopened_areTheSameAndContinueTheChain()
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
        }

        using var reopened = Open();
        reopened.Append(_identity, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = Of(5) });

        reopened.BrokenAt.ShouldBeNull();
        reopened.List(null, 10).Select(entry => (entry.Sequence, entry.Type)).ShouldBe(
        [
            (5, EntryType.CassettesLoaded), (4, EntryType.DispenseResult), (3, EntryType.DispenseIntent),
            (2, EntryType.ClaimAttempt), (1, EntryType.CassettesLoaded),
        ]);
        reopened.List(3, 1).Single().Sequence.ShouldBe(2);
    }

    [Fact]
    public void Entry_signed_isVerifiedByThePublicKeyAndNamesItsPredecessor()
    {
        using var journal = Open();
        WriteWithdrawal(journal);

        var (bytes, signature) = journal.ReadSigned(4, _identity);

        _identity.Key.VerifyData(bytes, signature, HashAlgorithmName.SHA256).ShouldBeTrue();
        var text = Encoding.UTF8.GetString(bytes);
        text.ShouldContain($"\"commandId\":\"{Command}\"");
        text.ShouldContain("\"dispensed\":{\"minorUnits\":10000,\"currency\":\"PLN\"}");
        text.ShouldContain(Convert.ToHexStringLower(SHA256.HashData(journal.ReadSigned(3, _identity).Bytes)));
    }

    [Fact]
    public void Entry_sentAfterTheKeyChanged_isSignedWithTheNewKey()
    {
        using var journal = Open();
        WriteWithdrawal(journal);
        using var newIdentity = new DeviceIdentity(_identity.DeviceId, ECDsa.Create(ECCurve.NamedCurves.nistP256));

        var (bytes, signature) = journal.ReadSigned(4, newIdentity);

        newIdentity.Key.VerifyData(bytes, signature, HashAlgorithmName.SHA256).ShouldBeTrue();
        bytes.ShouldBe(journal.ReadSigned(4, _identity).Bytes);
    }

    [Fact]
    public void State_afterEveryStep_saysWhatIsUnfinished()
    {
        using var journal = Open();
        journal.Append(_identity, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = Of(5) });
        journal.State.OpenClaim.ShouldBeNull();

        journal.Append(_identity, Entry(EntryType.ClaimAttempt));
        journal.State.OpenClaim!.CommandId.ShouldBe(Command);
        journal.State.OpenIntent.ShouldBeNull();

        journal.Append(_identity, Entry(EntryType.DispenseIntent) with { Notes = Of(1) });
        journal.State.OpenClaim.ShouldBeNull();
        journal.State.OpenIntent!.CommandId.ShouldBe(Command);
        journal.State.Cassettes.ShouldBe(Of(4));

        // Nothing came out, so the note is back in its cassette.
        var result = journal.Append(_identity, Entry(EntryType.DispenseResult) with { Dispensed = new(0, "PLN"), Notes = Of(0) });
        journal.State.OpenIntent.ShouldBeNull();
        journal.State.Cassettes.ShouldBe(Of(5));
        journal.State.UnsentResults.Single().Sequence.ShouldBe(result.Sequence);

        journal.SaveAnswer(result.Sequence, "accepted");
        journal.State.UnsentResults.ShouldBeEmpty();
    }

    [Fact]
    public void State_reopened_isRebuiltFromEntries()
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
            journal.Append(_identity, Entry(EntryType.ClaimAttempt) with { CommandId = Guid.CreateVersion7() });
            journal.Append(_identity, Entry(EntryType.ClaimRefused) with { CommandId = journal.State.OpenClaim!.CommandId });
        }

        using var reopened = Open();

        reopened.State.UnsentResults.Single().Sequence.ShouldBe(4);
        reopened.State.OpenClaim.ShouldBeNull();
        reopened.State.Cassettes.ShouldBe(Of(4));
    }

    [Theory]
    [InlineData("UPDATE entries SET bytes = CAST(replace(CAST(bytes AS TEXT), '\"minorUnits\":10000', '\"minorUnits\":20000') AS BLOB) WHERE sequence = 4", 4)]
    [InlineData("UPDATE entries SET signature = randomblob(64) WHERE sequence = 2", 2)]
    [InlineData("DELETE FROM entries WHERE sequence = 2", 2)]
    [InlineData("DELETE FROM entries WHERE sequence = 1", 1)]
    [InlineData("DELETE FROM entries WHERE sequence = 4", 4)]
    [InlineData("DELETE FROM entries", 1)]
    [InlineData("UPDATE entries SET sequence = -1 WHERE sequence = 2; UPDATE entries SET sequence = 2 WHERE sequence = 3; UPDATE entries SET sequence = 3 WHERE sequence = -1", 2)]
    [InlineData("DELETE FROM head", 5)]
    public void JournalChanged_opened_isBrokenFromThatNumberAndRefusesEntries(string change, long brokenAt)
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
        }

        Change(change);

        using var changed = Open();

        changed.BrokenAt.ShouldBe(brokenAt);
        Should.Throw<InvalidOperationException>(() => changed.Append(_identity, Entry(EntryType.ClaimAttempt)));
    }

    [Fact]
    public void Journal_removed_isBrokenForDeviceWithKey()
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
        }

        System.IO.File.Delete(File);

        using var empty = OpenAs(_identity);
        empty.BrokenAt.ShouldBe(1);
    }

    /// <summary>Right in every detail, but written by another device.</summary>
    [Fact]
    public void Journal_ofAnotherKey_isBroken()
    {
        using var forger = NewIdentity();
        using (var journal = OpenAs(null))
        {
            journal.Entrust(null, forger);
            journal.Append(forger, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = Of(5) });
        }

        using var opened = OpenAs(_identity);

        opened.BrokenAt.ShouldBe(2);
    }

    /// <summary>The end is signed over the last entry and not only over its number.</summary>
    [Fact]
    public void LastEntry_replacedAndSignedWithAnotherKey_isBroken()
    {
        using var forger = NewIdentity();
        byte[] bytes;
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
            bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(journal.ReadSigned(4, _identity).Bytes)
                .Replace("\"minorUnits\":10000", "\"minorUnits\":0", StringComparison.Ordinal));
        }

        Change("INSERT INTO public_keys VALUES ($1, $2)", forger.KeyId, forger.Key.ExportSubjectPublicKeyInfo());
        Change("UPDATE entries SET bytes = $1, signature = $2, key_id = $3 WHERE sequence = 4",
            bytes, forger.Key.SignData(bytes, HashAlgorithmName.SHA256), forger.KeyId);

        using var opened = OpenAs(_identity);
        opened.BrokenAt.ShouldBe(5);
    }

    /// <summary>Anybody can add a key and sign what they like with it. It must not stop the program.</summary>
    [Theory]
    [InlineData("not JSON", true)]
    [InlineData("null", true)]
    [InlineData("{\"sequence\":5,\"type\":\"DispenseIntent\"}", true)]
    [InlineData("{\"sequence\":5,\"type\":\"DispenseIntent\",\"previousHash\":\"$\"}", true)]
    [InlineData("{\"sequence\":5,\"type\":\"Unknown\"}", true)]
    [InlineData("not JSON", false)]
    public void UnreadableEntry_signedWithAnotherKey_breaksTheJournal(string text, bool isRealKey)
    {
        using var forger = NewIdentity();
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
            text = text.Replace("$", Convert.ToHexStringLower(SHA256.HashData(journal.ReadSigned(4, _identity).Bytes)), StringComparison.Ordinal);
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var publicKey = isRealKey ? forger.Key.ExportSubjectPublicKeyInfo() : [1, 2, 3];
        var keyId = Convert.ToHexStringLower(SHA256.HashData(publicKey));
        Change("INSERT INTO public_keys VALUES ($1, $2)", keyId, publicKey);
        Change("INSERT INTO entries VALUES (5, $1, $2, $3)", bytes, forger.Key.SignData(bytes, HashAlgorithmName.SHA256), keyId);

        using var opened = OpenAs(_identity);

        opened.BrokenAt.ShouldNotBeNull();
        opened.State.ShouldBe(new JournalState());
        opened.List(null, 10).Count.ShouldBeGreaterThanOrEqualTo(4);
    }

    /// <summary>SQLite keeps a value of any type in any column.</summary>
    [Theory]
    [InlineData("UPDATE entries SET bytes = 'text' WHERE sequence = 4")]
    [InlineData("UPDATE entries SET bytes = 5 WHERE sequence = 4")]
    [InlineData("UPDATE entries SET signature = 5 WHERE sequence = 4")]
    [InlineData("UPDATE entries SET signature = x'' WHERE sequence = 4")]
    [InlineData("UPDATE entries SET key_id = x'00' WHERE sequence = 4")]
    [InlineData("UPDATE public_keys SET public_key = 'text'")]
    [InlineData("UPDATE head SET signature = 'text'")]
    [InlineData("UPDATE head SET sequence = 'text'")]
    public void ValueOfAnotherType_writtenByHand_breaksTheJournal(string change)
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
        }

        Change(change);

        using var opened = OpenAs(_identity);

        opened.BrokenAt.ShouldNotBeNull();
        opened.State.ShouldBe(new JournalState());
    }

    [Fact]
    public void Entries_withoutTheKeyOfTheDevice_areNotTrusted()
    {
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
        }

        using var opened = OpenAs(null);

        opened.BrokenAt.ShouldBe(5);
        Should.Throw<InvalidOperationException>(() => opened.Entrust(null, _identity));
    }

    /// <summary>The process may end just before or just after the new key is stored, and more than once.</summary>
    [Fact]
    public void KeyChange_interrupted_leavesTheJournalValidForBothKeys()
    {
        using var second = NewIdentity();
        using var third = NewIdentity();
        using (var journal = Open())
        {
            WriteWithdrawal(journal);
            journal.Entrust(_identity, second);
        }

        IsValidFor(_identity).ShouldBeTrue();
        IsValidFor(second).ShouldBeTrue();
        IsValidFor(third).ShouldBeFalse();
        using (var journal = OpenAs(second))
        {
            journal.Entrust(second, third);
        }

        IsValidFor(_identity).ShouldBeFalse();
        IsValidFor(second).ShouldBeTrue();
        IsValidFor(third).ShouldBeTrue();
        using (var journal = OpenAs(third))
        {
            journal.Append(third, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = Of(5) });
        }

        IsValidFor(second).ShouldBeFalse();
        IsValidFor(third).ShouldBeTrue();

        bool IsValidFor(DeviceIdentity identity)
        {
            using var journal = OpenAs(identity);

            return journal.BrokenAt is null;
        }
    }

    [Fact]
    public void Journal_openedByTwoProcesses_belongsToTheFirst()
    {
        using var first = Open();

        Should.Throw<SqliteException>(() => Open().Dispose());
    }

    [Fact]
    public void Settings_reopened_areKept()
    {
        using (var journal = Open())
        {
            journal.SaveSetting("session", "a");
            journal.SaveSetting("session", "b");
        }

        using var reopened = Open();
        reopened.ReadSetting("session").ShouldBe("b");
        reopened.SaveSetting("session", null);
        reopened.ReadSetting("session").ShouldBeNull();
    }

    private static DeviceIdentity NewIdentity() => new(Guid.CreateVersion7(), ECDsa.Create(ECCurve.NamedCurves.nistP256));

    private static JournalEntry Entry(EntryType type) =>
        new() { Type = type, CommandId = Command, TransactionId = Transaction, Amount = new(10_000, "PLN") };

    private static Notes Of(int count) => new(new Dictionary<long, int> { [10_000] = count });

    private void WriteWithdrawal(DeviceJournal journal)
    {
        journal.Append(_identity, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = Of(5) });
        journal.Append(_identity, Entry(EntryType.ClaimAttempt));
        journal.Append(_identity, Entry(EntryType.DispenseIntent) with { Notes = Of(1) });
        journal.Append(_identity, Entry(EntryType.DispenseResult) with { Dispensed = new(10_000, "PLN"), Notes = Of(1) });
    }

    /// <summary>Starts with the empty journal of a device that has just been registered.</summary>
    private DeviceJournal Open()
    {
        if (!System.IO.File.Exists(File))
        {
            using var unregistered = OpenAs(null);
            unregistered.Entrust(null, _identity);
        }

        return OpenAs(_identity);
    }

    private DeviceJournal OpenAs(DeviceIdentity? identity) =>
        new(File, new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)), identity);

    private void Change(string sql, params object[] values)
    {
        using var connection = new SqliteConnection($"Data Source={File};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text comes from the tests.
        command.CommandText = sql;
#pragma warning restore CA2100
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue($"${i + 1}", values[i]);
        }

        command.ExecuteNonQuery().ShouldBeGreaterThan(0);
    }
}
