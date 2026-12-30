using System.Security.Claims;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace CashBridge.Devices;

internal static class JournalEndpoints
{
    private const int MaxEntries = 100;

    /// <summary>Enough for the longest entries in base64.</summary>
    private const long MaxRequest = 2 * 1024 * 1024;

    public static void Map(IEndpointRouteBuilder endpoints) =>
        // Also for a suspended device: the reason of the suspension may be exactly what the journal explains.
        endpoints.MapPost("/v1/device/journal", ReceiveAsync)
            .RequireAuthorization(AccessPolicies.Device)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequest));

    private static async Task<IResult> ReceiveAsync(
        JournalBatch request, ClaimsPrincipal user, DeviceJournals journals, CancellationToken cancellationToken)
    {
        var entries = request.Entries.Take(MaxEntries).Select(Decode).OfType<SignedBytes>().ToList();
        var report = Decode(request.Broken);
        if (entries.Count != request.Entries.Count || (request.Broken is not null && report is null))
        {
            return JournalErrors.Invalid.ToProblem(StatusCodes.Status400BadRequest);
        }

        var answer = await journals.ReceiveAsync(user.GetDeviceId(), entries, report, cancellationToken);
        if (answer.Error is not { } error)
        {
            return TypedResults.Ok(new Received(answer.LastSequence));
        }

        var problem = error.ToProblem(error == CommandErrors.SignatureInvalid || error == JournalErrors.Invalid
            ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
        problem.ProblemDetails.Extensions["lastSequence"] = answer.LastSequence;
        if (answer.BrokenFrom is { } brokenFrom)
        {
            problem.ProblemDetails.Extensions["brokenFrom"] = brokenFrom;
            problem.ProblemDetails.Extensions["reason"] = answer.Reason;
        }

        return problem;
    }

    private static SignedBytes? Decode(SignedEntry? sent) =>
        sent is not null && SignedJson.Decode(sent.Entry) is { } entry && SignedJson.Decode(sent.Signature) is { } signature
            ? new SignedBytes(entry, signature)
            : null;

    private sealed record JournalBatch(IReadOnlyList<SignedEntry?> Entries, SignedEntry? Broken = null);

    private sealed record SignedEntry(string Entry, string Signature);

    private sealed record Received(long LastSequence);
}
