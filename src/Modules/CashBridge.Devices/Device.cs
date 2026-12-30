using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>A physical device of an operator. It is never deleted, because sessions and transactions refer to it.</summary>
internal sealed class Device
{
    public const int MaxAddressLength = 300;

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);

    public required DeviceId Id { get; init; }

    public required ParticipantId OperatorId { get; init; }

    public required DeviceType Type { get; init; }

    /// <summary>Shown to customers before they agree to a payment.</summary>
    public required string Address { get; init; }

    public required DeviceCapabilities Capabilities { get; init; }

    public required List<Currency> Currencies { get; init; }

    public DeviceState State { get; private set; }

    /// <summary>The key that the device signs with now. Set exactly when the device is active or suspended.</summary>
    public string? KeyId { get; private set; }

    public byte[]? CodeHash { get; private set; }

    public DateTimeOffset? CodeExpiresAt { get; private set; }

    /// <summary>Gives the device a new code. The previous one stops working.</summary>
    public DateTimeOffset ExpectCode(byte[] hash, DateTimeOffset now)
    {
        (CodeHash, CodeExpiresAt) = (hash, now + CodeLifetime);

        return CodeExpiresAt.Value;
    }

    public void Register(DeviceKey key) => (State, KeyId) = (DeviceState.Active, key.Id);

    public void ReplaceKey(DeviceKey key) => KeyId = key.Id;

    public void Apply(DeviceChange change)
    {
        State = change.To;
        if (change.EndsAccess)
        {
            (KeyId, CodeHash, CodeExpiresAt) = (null, null, null);
        }
    }
}
