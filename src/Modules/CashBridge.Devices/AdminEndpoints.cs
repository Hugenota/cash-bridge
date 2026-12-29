using System.Security.Claims;
using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Devices;

internal static class AdminEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/devices", ListAsync).RequireAuthorization(AccessPolicies.AdminRead);

        var changes = endpoints.MapGroup("/admin/devices").RequireAuthorization(AccessPolicies.AdminManage);
        changes.MapPost("", CreateAsync);
        changes.MapPost("{id:guid}/registration-code", IssueCodeAsync);
        MapChange("suspend", DeviceChange.Suspend);
        MapChange("activate", DeviceChange.Activate);
        MapChange("revoke-key", DeviceChange.RevokeKey);
        MapChange("retire", DeviceChange.Retire);

        void MapChange(string name, DeviceChange change) => changes.MapPost(
            $"{{id:guid}}/{name}",
            async (Guid id, ClaimsPrincipal user, DeviceRegistry registry, CancellationToken cancellationToken) =>
            {
                var result = await registry.ChangeAsync(new DeviceId(id), change, NameOf(user), cancellationToken);

                return result.IsSuccess ? Results.NoContent() : Refuse(result.Error);
            });
    }

    private static async Task<IResult> ListAsync(DevicesDbContext context, CancellationToken cancellationToken) =>
        TypedResults.Ok((await context.Devices.AsNoTracking().OrderBy(device => device.Id).ToListAsync(cancellationToken)).Select(View));

    private static async Task<IResult> CreateAsync(
        NewDevice request, ClaimsPrincipal user, DeviceRegistry registry, CancellationToken cancellationToken)
    {
        // The JSON reader also accepts a number, even one without a name.
        if (!Enum.IsDefined(request.Type))
        {
            return new Error("invalid_request", "The type of the device is unknown.").ToProblem(StatusCodes.Status400BadRequest);
        }

        var result = await registry.CreateAsync(
            new Device
            {
                Id = DeviceId.New(),
                OperatorId = request.OperatorId,
                Type = request.Type,
                Address = request.Address,
                Capabilities = request.Capabilities,
                Currencies = [.. request.Currencies],
            },
            NameOf(user),
            cancellationToken);

        return result.IsSuccess
            ? TypedResults.Created((string?)null, View(result.Value))
            : result.Error.ToProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> IssueCodeAsync(
        Guid id, HttpContext http, ClaimsPrincipal user, DeviceRegistry registry, CancellationToken cancellationToken)
    {
        var result = await registry.IssueCodeAsync(new DeviceId(id), NameOf(user), cancellationToken);
        http.Response.Headers.CacheControl = "no-store";

        return result.IsSuccess ? TypedResults.Ok(result.Value) : Refuse(result.Error);
    }

    private static ProblemHttpResult Refuse(Error error) =>
        error.ToProblem(error == DeviceRegistry.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict);

    private static string NameOf(ClaimsPrincipal user) => user.Identity!.Name!;

    private static DeviceView View(Device device) => new(
        device.Id, device.OperatorId, device.Type, device.Address, device.Capabilities, device.Currencies, device.State.ToString(), device.KeyId);

    private sealed record NewDevice(
        ParticipantId OperatorId, DeviceType Type, string Address, DeviceCapabilities Capabilities, IReadOnlyList<Currency> Currencies);

    private sealed record DeviceView(
        DeviceId Id,
        ParticipantId OperatorId,
        DeviceType Type,
        string Address,
        DeviceCapabilities Capabilities,
        IReadOnlyList<Currency> Currencies,
        string State,
        string? KeyId);
}
