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
        var entries = new List<SignedBytes>();
        foreach (var sent in request.Entries.Take(MaxEntries))
        {
            if (sent is not null && SignedJson.Decode(sent.Entry) is { } entry && SignedJson.Decode(sent.Signature) is { } signature)
            {
                entries.Add(new SignedBytes(entry, signature));
            }
        }

        if (entries.Count != request.Entries.Count || request.BrokenFrom <= 0)
        {
            return JournalErrors.Invalid.ToProblem(StatusCodes.Status400BadRequest);
        }

        var answer = await journals.ReceiveAsync(user.GetDeviceId(), entries, request.BrokenFrom, cancellationToken);
        if (answer.Error is not { } error)
        {
            return TypedResults.Ok(new Received(answer.LastSequence));
        }

        var problem = error.ToProblem(StatusCodes.Status409Conflict);
        problem.ProblemDetails.Extensions["lastSequence"] = answer.LastSequence;
        if (answer.BrokenFrom is { } brokenFrom)
        {
            problem.ProblemDetails.Extensions["brokenFrom"] = brokenFrom;
            problem.ProblemDetails.Extensions["reason"] = answer.Reason;
        }

        return problem;
    }

    private sealed record JournalBatch(IReadOnlyList<SignedEntry?> Entries, long? BrokenFrom = null);

    private sealed record SignedEntry(string Entry, string Signature);

    private sealed record Received(long LastSequence);
}
