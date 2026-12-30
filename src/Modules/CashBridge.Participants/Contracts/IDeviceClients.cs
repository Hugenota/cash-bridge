using CashBridge.SharedKernel;

namespace CashBridge.Participants.Contracts;

/// <summary>The access of devices to the API. A device proves who it is by signing with its private key (private_key_jwt).</summary>
/// <remarks>Both methods save at once and may be repeated, so a caller can call them before it saves its own changes.</remarks>
public interface IDeviceClients
{
    /// <summary>
    /// Lets the device in with this key only, a P-256 key as a DER SubjectPublicKeyInfo. The previous key and the tokens
    /// received with it stop working at once. The identifier of the device is also its <c>client_id</c>.
    /// </summary>
    Task SetKeyAsync(DeviceId id, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken);

    /// <summary>Takes the access away, together with every token.</summary>
    Task RemoveAsync(DeviceId id, CancellationToken cancellationToken);
}
