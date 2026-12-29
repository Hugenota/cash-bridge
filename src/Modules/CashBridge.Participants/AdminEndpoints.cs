using System.Security.Claims;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants;

internal static class AdminEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var participants = endpoints.MapGroup("/admin/participants");
        participants.MapGet("", ListAsync).RequireAuthorization(AccessPolicies.AdminRead);
        participants.MapPost("{id:guid}/suspend", (Guid id, ClaimsPrincipal user, ParticipantsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            SetActiveAsync(id, false, user, context, clock, cancellationToken)).RequireAuthorization(AccessPolicies.AdminManage);
        participants.MapPost("{id:guid}/activate", (Guid id, ClaimsPrincipal user, ParticipantsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            SetActiveAsync(id, true, user, context, clock, cancellationToken)).RequireAuthorization(AccessPolicies.AdminManage);
    }

    private static async Task<IResult> ListAsync(ParticipantsDbContext context, CancellationToken cancellationToken) =>
        TypedResults.Ok(await context.Participants
            .OrderBy(participant => participant.Name)
            .Select(participant => new ParticipantView(
                participant.Id, participant.Name, participant.Type.ToString(), participant.ClientId, participant.IsActive))
            .ToListAsync(cancellationToken));

    private static async Task<IResult> SetActiveAsync(
        Guid id, bool active, ClaimsPrincipal user, ParticipantsDbContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        // The lock on the row makes requests sent together wait, so only the first one changes and records anything.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await context.Participants
            .FromSql($"SELECT * FROM participants.participants WHERE id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken) is not { } participant)
        {
            return new Error("participant_not_found", "There is no such participant.").ToProblem(StatusCodes.Status404NotFound);
        }

        if (participant.SetActive(active))
        {
            context.Add(new AdminAction(
                clock.GetUtcNow(), user.FindFirstValue(Claims.Name)!, active ? "participant.activated" : "participant.suspended", id.ToString()));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return TypedResults.NoContent();
    }

    private sealed record ParticipantView(ParticipantId Id, string Name, string Type, string? ClientId, bool IsActive);
}
