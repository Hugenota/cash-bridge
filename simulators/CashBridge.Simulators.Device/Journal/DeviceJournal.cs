using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CashBridge.Simulators.Device.Journal;

/// <summary>
/// The memory of the device: signed entries that are only added, each on the disk before the method returns. The end of the
/// chain is always signed by the current key of the device, and the chain leads from there to the first entry. So nobody
/// without the private key can change, shorten, replace or remove the journal unnoticed. The public keys in the file prove
/// nothing by themselves, because anybody could add one.
/// </summary>
internal sealed class DeviceJournal : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private byte[] _lastBytes = [];
    private long _last;

    /// <summary>Opens the journal of <paramref name="identity"/>, which is null while the device has never been registered.</summary>
    public DeviceJournal(string file, TimeProvider clock, DeviceIdentity? identity)
    {
        _clock = clock;
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 1 }.ToString());
        try
        {
            _connection.Open();
            // The exclusive lock stays until the process ends: two processes with one journal could pay out twice.
            // The highest level of synchronization makes an entry survive a power cut.
            Execute("PRAGMA locking_mode = EXCLUSIVE; PRAGMA journal_mode = DELETE; PRAGMA synchronous = EXTRA; BEGIN EXCLUSIVE; COMMIT;");
            Execute(
                """
                CREATE TABLE IF NOT EXISTS entries (sequence INTEGER PRIMARY KEY, bytes BLOB NOT NULL, signature BLOB NOT NULL, key_id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS head (id INTEGER PRIMARY KEY, sequence INTEGER NOT NULL, signature BLOB NOT NULL, key_id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS public_keys (id TEXT PRIMARY KEY, public_key BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS answers (sequence INTEGER PRIMARY KEY, answer TEXT NOT NULL, received_at TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS settings (name TEXT PRIMARY KEY, value TEXT NOT NULL);
                """);
            VerifyAndReplay(identity);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>The number of the first entry that cannot be trusted, or null. A broken journal takes no more entries.</summary>
    public long? BrokenAt { get; private set; }

    public JournalState State { get; private set; } = new();

    /// <summary>The number of the last entry.</summary>
    public long Last => _last;

    public JournalEntry Append(DeviceIdentity identity, JournalEntry entry)
    {
        lock (_lock)
        {
            ThrowIfBroken();
            var added = entry with
            {
                Sequence = _last + 1,
                OccurredAt = _clock.GetUtcNow(),
                PreviousHash = Hash(_lastBytes),
                DeviceId = identity.DeviceId,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(added, JournalEntry.Json);
            using (var transaction = _connection.BeginTransaction())
            {
                Execute("INSERT OR IGNORE INTO public_keys VALUES ($1, $2)", identity.KeyId, identity.Key.ExportSubjectPublicKeyInfo());
                Execute("INSERT INTO entries VALUES ($1, $2, $3, $4)", added.Sequence, bytes, Sign(identity, bytes), identity.KeyId);
                Execute("DELETE FROM head");
                SignEnd(1, identity, added.Sequence, bytes);
                transaction.Commit();
            }

            (_last, _lastBytes, State) = (added.Sequence, bytes, State.After(added));

            return added;
        }
    }

    /// <summary>
    /// Prepares the journal for a new key. Call it before the key is stored: if the process ends between the two steps, the
    /// journal is still right for whichever key the device finds after the restart.
    /// </summary>
    public void Entrust(DeviceIdentity? current, DeviceIdentity next)
    {
        lock (_lock)
        {
            // A new signature would hide what somebody has done to the journal.
            ThrowIfBroken();
            using var transaction = _connection.BeginTransaction();
            Execute("DELETE FROM head");
            if (current is not null)
            {
                SignEnd(1, current, _last, _lastBytes);
            }

            SignEnd(2, next, _last, _lastBytes);
            transaction.Commit();
        }
    }

    /// <summary>
    /// Returns the bytes of the entry with a signature of the current key. The server accepts no other, so an entry that
    /// waited while the key was replaced is signed again.
    /// </summary>
    public (byte[] Bytes, byte[] Signature) ReadSigned(long sequence, DeviceIdentity identity)
    {
        lock (_lock)
        {
            // A new signature under a changed entry would make it look right.
            ThrowIfBroken();
            using var command = Command("SELECT bytes, signature, key_id FROM entries WHERE sequence = $1", sequence);
            using var reader = command.ExecuteReader();
            reader.Read();
            var bytes = reader.GetFieldValue<byte[]>(0);

            return (bytes, reader.GetString(2) == identity.KeyId ? reader.GetFieldValue<byte[]>(1) : Sign(identity, bytes));
        }
    }

    /// <summary>
    /// Takes no more entries, because the server knows something about this journal that does not fit. The next start asks the
    /// server again before anything else, so this is not stored.
    /// </summary>
    public void Distrust(long from)
    {
        lock (_lock)
        {
            BrokenAt ??= from;
        }
    }

    /// <summary>Remembers what the server answered, so the result is not sent again.</summary>
    public void SaveAnswer(long sequence, string answer)
    {
        lock (_lock)
        {
            Execute("INSERT OR REPLACE INTO answers VALUES ($1, $2, $3)", sequence, answer, _clock.GetUtcNow().ToString("O"));
            State = State.AfterAnswer(sequence);
        }
    }

    /// <summary>
    /// The newest entries first, starting below <paramref name="before"/>. Nothing from the place where the journal is broken.
    /// </summary>
    public IReadOnlyList<JournalEntry> List(long? before, int count)
    {
        lock (_lock)
        {
            using var command = Command("SELECT bytes FROM entries WHERE sequence < $1 ORDER BY sequence DESC LIMIT $2", Math.Min(before ?? long.MaxValue, BrokenAt ?? long.MaxValue), count);
            using var reader = command.ExecuteReader();
            var entries = new List<JournalEntry>();
            while (reader.Read())
            {
                entries.Add(Read(reader.GetFieldValue<byte[]>(0)));
            }

            return entries;
        }
    }

    public string? ReadSetting(string name)
    {
        lock (_lock)
        {
            using var command = Command("SELECT value FROM settings WHERE name = $1", name);

            return (string?)command.ExecuteScalar();
        }
    }

    /// <summary>For things that are only convenient to remember. They are not signed.</summary>
    public void SaveSetting(string name, string? value)
    {
        lock (_lock)
        {
            if (value is null)
            {
                Execute("DELETE FROM settings WHERE name = $1", name);
            }
            else
            {
                Execute("INSERT OR REPLACE INTO settings VALUES ($1, $2)", name, value);
            }
        }
    }

    public void Dispose() => _connection.Dispose();

    private static JournalEntry Read(byte[] bytes) => JsonSerializer.Deserialize<JournalEntry>(bytes, JournalEntry.Json)!;

    private static JournalEntry? TryRead(byte[] bytes)
    {
        try
        {
            return Read(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] End(long sequence, byte[] lastBytes) => Encoding.ASCII.GetBytes($"last entry: {sequence} {Hash(lastBytes)}");

    /// <summary>The statement for the server that the journal cannot be trusted. It is signed, so nobody else can make it.</summary>
    public static (byte[] Bytes, byte[] Signature) SignReport(DeviceIdentity identity, long brokenFrom)
    {
        var report = JsonSerializer.SerializeToUtf8Bytes(new { type = "JournalBroken", deviceId = identity.DeviceId, brokenFrom });

        return (report, Sign(identity, report));
    }

    private static byte[] Sign(DeviceIdentity identity, byte[] bytes) => identity.Key.SignData(bytes, HashAlgorithmName.SHA256);

    private void ThrowIfBroken()
    {
        if (BrokenAt is not null)
        {
            throw new InvalidOperationException($"The journal is broken from entry {BrokenAt}.");
        }
    }

    private void SignEnd(int row, DeviceIdentity identity, long sequence, byte[] lastBytes) =>
        Execute("INSERT INTO head VALUES ($1, $2, $3, $4)", row, sequence, Sign(identity, End(sequence, lastBytes)), identity.KeyId);

    /// <summary>Counts on the entries only when all of them are right, so what somebody else wrote is never carried out.</summary>
    private void VerifyAndReplay(DeviceIdentity? identity)
    {
        var entries = new List<JournalEntry>();
        using (var command = Command("SELECT sequence, bytes, signature, key_id FROM entries ORDER BY sequence"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var bytes = reader.GetFieldValue<byte[]>(1);
                if (reader.GetInt64(0) != _last + 1
                    || !IsSigned(bytes, reader.GetFieldValue<byte[]>(2), reader.GetString(3))
                    || TryRead(bytes) is not { } entry
                    || entry.Sequence != _last + 1
                    || entry.PreviousHash != Hash(_lastBytes))
                {
                    BrokenAt = _last + 1;

                    return;
                }

                entries.Add(entry);
                (_last, _lastBytes) = (entry.Sequence, bytes);
            }
        }

        if (!IsEndSigned(identity))
        {
            BrokenAt = _last + 1;

            return;
        }

        var state = entries.Aggregate(State, (sum, entry) => sum.After(entry));
        using var answers = Command("SELECT sequence FROM answers");
        using var answered = answers.ExecuteReader();
        while (answered.Read())
        {
            state = state.AfterAnswer(answered.GetInt64(0));
        }

        State = state;
    }

    /// <summary>
    /// A device with a key always has a signed end, even without any entry, so a missing file is noticed as well. Without
    /// a key nobody can vouch for the entries.
    /// </summary>
    private bool IsEndSigned(DeviceIdentity? identity)
    {
        if (identity is null)
        {
            return _last == 0;
        }

        using var command = Command("SELECT signature FROM head WHERE key_id = $1 AND sequence = $2", identity.KeyId, _last);

        return command.ExecuteScalar() is byte[] signature
            && identity.Key.VerifyData(End(_last, _lastBytes), signature, HashAlgorithmName.SHA256);
    }

    private bool IsSigned(byte[] bytes, byte[] signature, string keyId)
    {
        using var command = Command("SELECT public_key FROM public_keys WHERE id = $1", keyId);
        if (command.ExecuteScalar() is not byte[] publicKey || Hash(publicKey) != keyId)
        {
            return false;
        }

        using var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
        }
        catch (CryptographicException)
        {
            return false;
        }

        return key.VerifyData(bytes, signature, HashAlgorithmName.SHA256);
    }

    private void Execute(string sql, params object[] values)
    {
        using var command = Command(sql, values);
        command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params object[] values)
    {
        var command = _connection.CreateCommand();
#pragma warning disable CA2100 // Every text is a constant of this class. Values are always parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue($"${i + 1}", values[i]);
        }

        return command;
    }
}
