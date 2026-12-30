using System.Security.Cryptography;
using CashBridge.Simulators.Device.Journal;

namespace CashBridge.UnitTests.DeviceSimulator;

public sealed class IdentityStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("identity-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void NewKey_beforeRegistration_survivesRestart()
    {
        using var first = new IdentityStore(_directory);
        var key = first.PendingPublicKey();

        using var restarted = new IdentityStore(_directory);

        restarted.Current.ShouldBeNull();
        restarted.PendingPublicKey().ShouldBe(key);
    }

    [Fact]
    public void Registration_accepted_survivesRestart()
    {
        var device = Guid.CreateVersion7();
        using var first = new IdentityStore(_directory);
        var key = first.PendingPublicKey();
        first.Accept(first.ReadPending(device));

        using var restarted = new IdentityStore(_directory);

        restarted.Current!.DeviceId.ShouldBe(device);
        Convert.ToBase64String(restarted.Current.Key.ExportSubjectPublicKeyInfo()).ShouldBe(key);
        restarted.PendingPublicKey().ShouldNotBe(key);
    }

    [Fact]
    public void KeyKnownToTheServer_dropped_isReplaced()
    {
        using var store = new IdentityStore(_directory);
        var key = store.PendingPublicKey();

        store.DropPending();

        store.PendingPublicKey().ShouldNotBe(key);
    }

    [Fact]
    public void PrivateKey_onDisk_isReadableOnlyByItsOwner()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such file mode.");
        using var store = new IdentityStore(_directory);
        store.PendingPublicKey();
        store.Accept(store.ReadPending(Guid.CreateVersion7()));
        store.PendingPublicKey();

        var files = Directory.GetFiles(_directory);

        files.Length.ShouldBe(2);
#pragma warning disable CA1416 // Skipped on Windows above.
        files.ShouldAllBe(file => File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
#pragma warning restore CA1416
    }

    [Fact]
    public void Identity_printed_showsNoKey()
    {
        using var identity = new DeviceIdentity(Guid.CreateVersion7(), ECDsa.Create(ECCurve.NamedCurves.nistP256));

        identity.ToString().ShouldBe(typeof(DeviceIdentity).FullName);
    }
}
