using System.Security.Claims;
using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace CashBridge.Devices;

internal static class CommandEndpoints
{
    private static readonly Error KeyRequired = new("idempotency_key_required", "The Idempotency-Key header is required.");
    private static readonly Error KeyInvalid = new(
        "idempotency_key_invalid", $"The Idempotency-Key header may have at most {DispenseCommand.MaxClaimKeyLength} characters.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var commands = endpoints.MapGroup("/v1/device/commands");
        commands.MapGet("pending", ListPendingAsync).RequireAuthorization(DevicePolicies.ActiveDevice);
        commands.MapPost("{id:guid}/claim", ClaimAsync).RequireAuthorization(DevicePolicies.ActiveDevice);
        // Also for a suspended device: cash that has left it must be accounted for.
        commands.MapPost("{id:guid}/result", ReportAsync).RequireAuthorization(AccessPolicies.Device);
    }

    private static async Task<IResult> ListPendingAsync(
        ClaimsPrincipal user, DispenseCommands commands, CancellationToken cancellationToken) =>
        TypedResults.Ok((await commands.ListPendingAsync(user.GetDeviceId(), cancellationToken)).Select(View));

    private static async Task<IResult> ClaimAsync(
        Guid id,
        [FromHeader(Name = "Idempotency-Key")] string? key,
        ClaimsPrincipal user,
        DispenseCommands commands,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return KeyRequired.ToProblem(StatusCodes.Status400BadRequest);
        }

        if (key.Length > DispenseCommand.MaxClaimKeyLength)
        {
            return KeyInvalid.ToProblem(StatusCodes.Status400BadRequest);
        }

        var result = await commands.ClaimAsync(id, user.GetDeviceId(), key, cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(View(result.Value)) : Refuse(result.Error);
    }

    private static async Task<IResult> ReportAsync(
        Guid id, SignedEntry request, ClaimsPrincipal user, DispenseCommands commands, CancellationToken cancellationToken)
    {
        var result = Decode(request.Entry) is { } entry && Decode(request.Signature) is { } signature
            ? await commands.ReportAsync(id, user.GetDeviceId(), entry, signature, cancellationToken)
            : CommandErrors.SignatureInvalid;

        return result.IsSuccess ? TypedResults.NoContent() : Refuse(result.Error);
    }

    private static byte[]? Decode(string text)
    {
        var bytes = new byte[text.Length];

        return Convert.TryFromBase64String(text, bytes, out var length) ? bytes[..length] : null;
    }

    private static ProblemHttpResult Refuse(Error error) => error.ToProblem(
        error == CommandErrors.NotFound ? StatusCodes.Status404NotFound
        : error == CommandErrors.SignatureInvalid || error == CommandErrors.ResultInvalid ? StatusCodes.Status400BadRequest
        : StatusCodes.Status409Conflict);

    private static CommandView View(DispenseCommand command) =>
        new(command.Id, command.TransactionId, command.Amount, command.ClaimDeadline);

    /// <summary>The entry is base64 of the bytes that were signed, so nothing on the way can change them.</summary>
    private sealed record SignedEntry(string Entry, string Signature);

    private sealed record CommandView(Guid CommandId, TransactionId TransactionId, Money Amount, DateTimeOffset ClaimDeadline);
}
