using System.Security.Claims;
using CashBridge.SharedKernel;
using OpenIddict.Abstractions;

namespace CashBridge.Participants.Contracts;

public static class DeviceClaims
{
    /// <summary>The name of the claim. Only the token endpoint sets it.</summary>
    public const string DeviceId = "device_id";

    /// <summary>
    /// Returns the device that sent the request. This is the only source of a device's identity: never read it from a request.
    /// </summary>
    public static DeviceId GetDeviceId(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return Guid.TryParse(user.FindFirst(DeviceId)?.Value, out var id)
            ? new DeviceId(id)
            : throw new InvalidOperationException("The caller is not a device. The endpoint needs the policy of a device.");
    }

    /// <summary>Returns when the token of the request ends, for connections that stay open longer than one request.</summary>
    public static DateTimeOffset GetTokenEnd(this ClaimsPrincipal user) =>
        user.GetExpirationDate() ?? throw new InvalidOperationException("The caller has no token that ends.");
}
