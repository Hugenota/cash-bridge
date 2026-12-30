using System.Security.Claims;
using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CashBridge.Devices;

/// <summary>What a device does for itself: registration, its key, and the data for its screen.</summary>
internal static class DeviceEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // Public, because a device has no access yet. The code from an administrator is the proof.
        endpoints.MapPost("/v1/device/registration", RegisterAsync).AllowAnonymous();
        endpoints.MapPut("/v1/device/key", ReplaceKeyAsync).RequireAuthorization(DevicePolicies.ActiveDevice);
        // Also for a suspended device, so its screen can say that it is out of service.
        endpoints.MapGet("/v1/device", GetAsync).RequireAuthorization(AccessPolicies.Device);
    }

    private static async Task<IResult> RegisterAsync(Registration request, DeviceRegistry registry, CancellationToken cancellationToken)
    {
        var result = await registry.RegisterAsync(request.Code, request.PublicKey, cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new Registered(result.Value))
            : result.Error.ToProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ReplaceKeyAsync(
        NewKey request, ClaimsPrincipal user, DeviceRegistry registry, CancellationToken cancellationToken)
    {
        var result = await registry.ReplaceKeyAsync(user.GetDeviceId(), request.PublicKey, request.Signature, cancellationToken);

        return result.IsSuccess
            ? TypedResults.NoContent()
            : result.Error.ToProblem(result.Error == DeviceRegistry.InvalidKey || result.Error == DeviceRegistry.InvalidSignature
                ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, IDeviceDirectory devices, CancellationToken cancellationToken) =>
        TypedResults.Ok(await devices.FindAsync(user.GetDeviceId(), cancellationToken));

    private sealed record Registration(string Code, string PublicKey);

    private sealed record Registered(DeviceId DeviceId);

    private sealed record NewKey(string PublicKey, string Signature);
}
