using System.Security.Claims;
using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Idempotency;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CashBridge.Transactions;

/// <summary>The sessions of a device. A session of another device looks exactly like a missing one.</summary>
internal static class DeviceEndpoints
{
    private static readonly Error OperationNotSupported =
        new("operation_not_supported", "This device cannot do this operation.");

    private static readonly Error CurrencyNotSupported =
        new("currency_not_supported", "This device does not have this currency.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var sessions = endpoints.MapGroup("/v1/device/sessions");
        sessions.MapPost("", OpenAsync)
            .RequireAuthorization(DevicePolicies.ActiveDevice)
            .RequireIdempotency<TransactionsDbContext>(callsOtherModules: true);
        // Also for a suspended device, so its screen can show how the current customer ends.
        sessions.MapGet("{id:guid}", FindAsync).RequireAuthorization(AccessPolicies.Device);
        sessions.MapPost("{id:guid}/cancel", CancelAsync)
            .RequireAuthorization(DevicePolicies.ActiveDevice)
            .RequireIdempotency<TransactionsDbContext>(callsOtherModules: true);
    }

    private static async Task<IResult> OpenAsync(
        OpenRequest request,
        HttpResponse response,
        ClaimsPrincipal user,
        IDeviceDirectory devices,
        DeviceSessions sessions,
        CancellationToken cancellationToken)
    {
        // The policy has already found this device, and a device is never deleted.
        var device = (await devices.FindAsync(user.GetDeviceId(), cancellationToken))!;
        if (!device.Capabilities.CanDispense)
        {
            return OperationNotSupported.ToProblem();
        }

        if (!device.Currencies.Contains(request.Amount.Currency))
        {
            return CurrencyNotSupported.ToProblem();
        }

        var result = await sessions.OpenAsync(device.Id, request.OperationType, request.Amount, cancellationToken);
        if (result.IsSuccess)
        {
            return TypedResults.Ok(result.Value);
        }

        if (result.Error == DeviceSessions.DeviceBusy)
        {
            // It is temporary, so the same key must work again later.
            response.Headers.RetryAfter = "2";
        }

        return result.Error.ToProblem();
    }

    private static async Task<IResult> FindAsync(
        Guid id, ClaimsPrincipal user, DeviceSessions sessions, CancellationToken cancellationToken) =>
        Answer(await sessions.FindAsync(user.GetDeviceId(), new SessionId(id), cancellationToken));

    private static async Task<IResult> CancelAsync(
        Guid id, ClaimsPrincipal user, DeviceSessions sessions, CancellationToken cancellationToken)
    {
        var device = user.GetDeviceId();

        return Answer(await sessions.CancelAsync(device, new SessionId(id), $"device:{device.Value}", cancellationToken));
    }

    private static IResult Answer(Result<DeviceSessionView> result) =>
        result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();

    private sealed record OpenRequest(OperationType OperationType, Money Amount);
}
