using System.Security.Cryptography;
using System.Text;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Devices;

/// <summary>
/// Everything that changes a device. Each change locks its row, so changes of one device never mix. Access to the API is
/// changed first, by the module Participants. When the save that follows fails, repeating the request finishes the job.
/// </summary>
internal sealed class DeviceRegistry(
    DevicesDbContext context, IParticipantDirectory participants, IDeviceClients clients, TimeProvider clock)
{
    public static readonly Error NotFound = new("device_not_found", "There is no such device.");

    public static readonly Error InvalidKey = new(
        "public_key_invalid", "Send a new P-256 public key as a base64 SubjectPublicKeyInfo. A key can be registered only once.");

    public static readonly Error InvalidSignature =
        new("signature_invalid", "Sign the bytes of the new public key with the current key of the device (ES256, base64).");

    private static readonly Error InvalidTransition = new("invalid_transition", "The device is in a state that does not allow this.");
    private static readonly Error BrokenJournal = new(
        "journal_broken", "The journal of the device cannot be trusted. Revoke its key and register it again with a new code.");

    private static readonly Error InvalidCode =
        new("registration_code_invalid", "The registration code is wrong, used or expired. Ask an administrator for a new one.");

    public async Task<Result<Device>> CreateAsync(Device device, string actor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(device.Address) || device.Address.Length > Device.MaxAddressLength || device.Address.Any(char.IsControl))
        {
            return new Error("address_invalid", $"The address must have 1 to {Device.MaxAddressLength} characters and no control characters.");
        }

        if (device.Currencies.Count == 0 || device.Currencies.Contains(null!) || device.Currencies.Distinct().Count() != device.Currencies.Count)
        {
            return new Error("currencies_invalid", "Give at least one currency, and each of them once.");
        }

        if (await participants.FindAsync(device.OperatorId, cancellationToken) is not { Type: ParticipantType.Operator })
        {
            return new Error("operator_not_found", "There is no such operator.");
        }

        context.Add(device);
        await RecordAndSaveAsync(device.Id, actor, "created", cancellationToken);

        return device;
    }

    /// <summary>Returns the code, which is not stored and cannot be shown again.</summary>
    public async Task<Result<IssuedCode>> IssueCodeAsync(DeviceId id, string actor, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is not { } device)
        {
            return NotFound;
        }

        if (device.State != DeviceState.Pending)
        {
            return InvalidTransition;
        }

        var code = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var expiresAt = device.ExpectCode(Hash(code), clock.GetUtcNow());
        await RecordAndSaveAsync(id, actor, "code_issued", cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new IssuedCode(code, expiresAt);
    }

    /// <summary>Exchanges a code for access. A device that lost the answer may repeat the request with the same key.</summary>
    public async Task<Result<DeviceId>> RegisterAsync(string code, string publicKey, CancellationToken cancellationToken)
    {
        if (DeviceKey.Read(publicKey) is not { } bytes)
        {
            return InvalidKey;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var hash = Hash(code);
        await context.Database.ExecuteSqlAsync($"SELECT 1 FROM devices.devices WHERE code_hash = {hash} FOR UPDATE", cancellationToken);
        var device = await context.Devices.SingleOrDefaultAsync(d => d.CodeHash == hash, cancellationToken);
        if (device is null || device.CodeExpiresAt <= clock.GetUtcNow())
        {
            return InvalidCode;
        }

        if (device.State != DeviceState.Pending)
        {
            return device.KeyId == DeviceKey.IdOf(bytes) ? device.Id : InvalidCode;
        }

        if (await AddKeyAsync(device, bytes, cancellationToken) is not { } key)
        {
            return InvalidKey;
        }

        device.Register(key);
        await RecordAndSaveAsync(device.Id, DeviceAction.ByDevice, DeviceAction.Registered, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return device.Id;
    }

    /// <summary>
    /// The device signs with the new key from now on. Repeating the request changes nothing. The signature of the current key
    /// is needed, because otherwise a stolen token would be enough to become the device for good.
    /// </summary>
    public async Task<Result> ReplaceKeyAsync(DeviceId id, string publicKey, string signature, CancellationToken cancellationToken)
    {
        if (DeviceKey.Read(publicKey) is not { } bytes)
        {
            return InvalidKey;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is not { State: DeviceState.Active } device)
        {
            return InvalidTransition;
        }

        if (device.KeyId == DeviceKey.IdOf(bytes))
        {
            return Result.Success;
        }

        var previous = device.KeyId;
        var current = await context.Keys.AsNoTracking().SingleAsync(key => key.Id == previous, cancellationToken);
        var signatureBytes = new byte[signature.Length];
        if (!Convert.TryFromBase64String(signature, signatureBytes, out var length) || !current.Verifies(bytes, signatureBytes[..length]))
        {
            return InvalidSignature;
        }

        if (await AddKeyAsync(device, bytes, cancellationToken) is not { } key)
        {
            return InvalidKey;
        }

        await EndKeyAsync(previous, cancellationToken);
        device.ReplaceKey(key);
        await RecordAndSaveAsync(id, DeviceAction.ByDevice, "key_replaced", cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Result.Success;
    }

    /// <summary>Succeeds also when the device already is in the wanted state.</summary>
    public async Task<Result> ChangeAsync(DeviceId id, DeviceChange change, string actor, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is not { } device)
        {
            return NotFound;
        }

        if (change.EndsAccess)
        {
            // Whatever the state says: an interrupted registration leaves access that the device does not show.
            await clients.RemoveAsync(id, cancellationToken);
        }

        if (device.State == change.To)
        {
            return Result.Success;
        }

        if (!change.From.Contains(device.State))
        {
            return InvalidTransition;
        }

        if (change == DeviceChange.Activate
            && await context.Journals.AsNoTracking().SingleOrDefaultAsync(j => j.DeviceId == id && j.IsCurrent, cancellationToken) is { BrokenAt: { } brokenAt }
            && !await context.IsRegisteredSinceAsync(id, brokenAt, cancellationToken))
        {
            // It would pay out without any proof.
            return BrokenJournal;
        }

        if (change.EndsAccess)
        {
            await EndKeyAsync(device.KeyId, cancellationToken);
        }

        device.Apply(change);
        await RecordAndSaveAsync(id, actor, change.Action, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Result.Success;
    }

    /// <summary>Waits for other changes of the device to end, and reads it only then.</summary>
    private async Task<Device?> LockAsync(DeviceId id, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync($"SELECT 1 FROM devices.devices WHERE id = {id.Value} FOR UPDATE", cancellationToken);

        return await context.Devices.SingleOrDefaultAsync(device => device.Id == id, cancellationToken);
    }

    /// <summary>Returns null when the key is already known, whoever used it.</summary>
    private async Task<DeviceKey?> AddKeyAsync(Device device, byte[] publicKey, CancellationToken cancellationToken)
    {
        var key = new DeviceKey { Id = DeviceKey.IdOf(publicKey), DeviceId = device.Id, PublicKey = publicKey, AddedAt = clock.GetUtcNow() };
        // Another device may be registering the same key right now. The second one must see the first before it gets access.
        await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key.Id}, 0))", cancellationToken);
        if (await context.Keys.AnyAsync(k => k.Id == key.Id, cancellationToken))
        {
            return null;
        }

        await clients.SetKeyAsync(device.Id, publicKey, cancellationToken);
        context.Add(key);

        return key;
    }

    private Task<int> EndKeyAsync(string? keyId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();

        return context.Keys.Where(key => key.Id == keyId)
            .ExecuteUpdateAsync(update => update.SetProperty(key => key.EndedAt, now), cancellationToken);
    }

    private Task<int> RecordAndSaveAsync(DeviceId id, string actor, string action, CancellationToken cancellationToken)
    {
        context.Add(new DeviceAction(clock.GetUtcNow(), id, actor, action));

        return context.SaveChangesAsync(cancellationToken);
    }

    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));
}

internal sealed record IssuedCode(string Code, DateTimeOffset ExpiresAt);
