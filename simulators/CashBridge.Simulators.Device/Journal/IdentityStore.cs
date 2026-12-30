using System.Security.Cryptography;
using System.Text;

namespace CashBridge.Simulators.Device.Journal;

/// <summary>Who the device is. A class and not a record, so printing it never shows the key.</summary>
internal sealed class DeviceIdentity(Guid deviceId, ECDsa key) : IDisposable
{
    public Guid DeviceId => deviceId;

    public ECDsa Key => key;

    /// <summary>The same identifier as on the server: SHA-256 of the public key.</summary>
    public string KeyId { get; } = Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    public void Dispose() => key.Dispose();
}

/// <summary>
/// Keeps the private key in a file that only the device can read. The key is created here and never leaves the directory.
/// A new key waits in its own file until the server accepts it, so a lost answer can be asked for again.
/// </summary>
internal sealed class IdentityStore : IDisposable
{
    private const string DeviceLine = "Device: ";

    private readonly string _file;
    private readonly string _pendingFile;

    public IdentityStore(string directory)
    {
        _file = Path.Combine(directory, "device.key");
        _pendingFile = Path.Combine(directory, "device.key.new");
        if (File.Exists(_file))
        {
            var text = File.ReadAllText(_file);
            var id = text[DeviceLine.Length..text.IndexOf('\n', StringComparison.Ordinal)];
            Current = new DeviceIdentity(Guid.Parse(id), ReadKey(text));
        }
    }

    /// <summary>Null until the device is registered.</summary>
    public DeviceIdentity? Current { get; private set; }

    public string PendingPublicKey()
    {
        if (!File.Exists(_pendingFile))
        {
            using var created = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            DurableFile.Write(_pendingFile, Encoding.ASCII.GetBytes(created.ExportPkcs8PrivateKeyPem()));
        }

        using var key = ReadKey(File.ReadAllText(_pendingFile));

        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>The identity that <see cref="Accept"/> will make the current one.</summary>
    public DeviceIdentity ReadPending(Guid deviceId) => new(deviceId, ReadKey(File.ReadAllText(_pendingFile)));

    /// <summary>The server has registered the new key. From now on the device signs with it.</summary>
    public void Accept(DeviceIdentity next)
    {
        DurableFile.Write(_file, Encoding.ASCII.GetBytes($"{DeviceLine}{next.DeviceId}\n{next.Key.ExportPkcs8PrivateKeyPem()}"));
        File.Delete(_pendingFile);
        // The previous one is not disposed, because a request that is being signed may still use it.
        Current = next;
    }

    /// <summary>The server knows this key already and will never accept it again.</summary>
    public void DropPending() => File.Delete(_pendingFile);

    public void Dispose() => Current?.Dispose();

    private static ECDsa ReadKey(string pem)
    {
        var key = ECDsa.Create();
        key.ImportFromPem(pem);

        return key;
    }
}
