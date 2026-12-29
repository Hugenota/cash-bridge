using System.Security.Claims;
using CashBridge.Participants.Contracts;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Idempotency;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

/// <summary>What a provider does with a withdrawal. A foreign transaction looks exactly like a missing one.</summary>
internal static class PartnerEndpoints
{
    private static readonly Error NotFound = new("transaction_not_found", "There is no such transaction.");

    private static readonly Error Suspended =
        new("participant_suspended", "A suspended participant cannot start new operations.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var partner = endpoints.MapGroup("/v1/partner");
        partner.MapPost("sessions/claim", ClaimAsync)
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>(callsOtherModules: true);

        var transaction = partner.MapGroup("transactions/{id:guid}");
        transaction.MapGet("", FindAsync).RequireAuthorization(AccessPolicies.Partner);
        transaction.MapPost("authorize", (
            Guid id, AuthorizeRequest request, ClaimsPrincipal user, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => w.Authorize(request.HoldReference, request.Amount, actor, now), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
        transaction.MapPost("decline", (
            Guid id, ClaimsPrincipal user, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => w.Decline(actor, now), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
        transaction.MapPost("cancel", (
            Guid id, ClaimsPrincipal user, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => w.Cancel(actor, now), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
    }

    private static async Task<IResult> ClaimAsync(
        ClaimRequest request,
        [FromHeader(Name = "Idempotency-Key")] string idempotencyKey,
        ClaimsPrincipal user,
        IParticipantDirectory participants,
        ClaimedSessions claimedSessions,
        CancellationToken cancellationToken)
    {
        var provider = user.GetParticipantId();
        if (await participants.FindAsync(provider, cancellationToken) is not { IsActive: true })
        {
            return Suspended.ToProblem();
        }

        var result = await claimedSessions.ClaimAsync(request.Token, provider, request.CustomerRef, idempotencyKey, cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new ClaimResponse(
                result.Value.Id, OperationType.Withdrawal, result.Value.Amount, result.Value.ExpiresAt))
            : result.Error.ToProblem();
    }

    private static async Task<IResult> FindAsync(
        Guid id, ClaimsPrincipal user, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        var (transactionId, provider) = (new TransactionId(id), user.GetParticipantId());
        var withdrawal = await context.Withdrawals.AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == transactionId && w.ProviderId == provider, cancellationToken);

        return withdrawal is null ? NotFound.ToProblem() : View(withdrawal, clock);
    }

    /// <summary>One step under a row lock. A refused step may still save something, such as the expiration.</summary>
    private static async Task<IResult> ChangeAsync(
        Guid id,
        ClaimsPrincipal user,
        TransactionsDbContext context,
        TimeProvider clock,
        Func<WithdrawalTransaction, string, DateTimeOffset, Result> change,
        CancellationToken cancellationToken)
    {
        var withdrawal = await context.FindForUpdateAsync(new TransactionId(id), cancellationToken);
        if (withdrawal is null || withdrawal.ProviderId != user.GetParticipantId())
        {
            return NotFound.ToProblem();
        }

        var result = change(withdrawal, $"client:{user.FindFirst("sub")!.Value}", clock.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken);

        return result.IsSuccess ? View(withdrawal, clock) : result.Error.ToProblem();
    }

    private static Ok<TransactionResponse> View(WithdrawalTransaction withdrawal, TimeProvider clock) =>
        TypedResults.Ok(new TransactionResponse(withdrawal.Id, withdrawal.StatusAt(clock.GetUtcNow()).ToString(), withdrawal.Amount));

    // Not records: the text form of a record would put the token or the customer reference in a log.
    private sealed class ClaimRequest
    {
        public required string Token { get; init; }

        public required string CustomerRef { get; init; }
    }

    private sealed record AuthorizeRequest(string HoldReference, Money Amount);

    private sealed record ClaimResponse(TransactionId TransactionId, OperationType OperationType, Money Amount, DateTimeOffset ExpiresAt);

    private sealed record TransactionResponse(TransactionId TransactionId, string Status, Money Amount);
}
