using System.Security.Claims;
using CashBridge.Devices.Contracts;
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
using Microsoft.Extensions.Options;
using Npgsql;

namespace CashBridge.Transactions;

/// <summary>What a provider does with a withdrawal. A foreign transaction looks exactly like a missing one.</summary>
internal static class PartnerEndpoints
{
    private static readonly Error NotFound = new("transaction_not_found", "There is no such transaction.");

    private static readonly Error HoldAlreadyUsed =
        new("hold_already_used", "This hold already pays for another withdrawal.");

    private static readonly Error Suspended =
        new("participant_suspended", "A suspended participant cannot start new operations.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var partner = endpoints.MapGroup("/v1/partner");
        partner.MapPost("sessions/claim", ClaimAsync)
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();

        var transaction = partner.MapGroup("transactions/{id:guid}");
        transaction.MapGet("", FindAsync).RequireAuthorization(AccessPolicies.Partner);
        transaction.MapPost("authorize", (
            Guid id,
            AuthorizeRequest request,
            ClaimsPrincipal user,
            TransactionsDbContext context,
            IOptions<WithdrawalTimes> times,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => Task.FromResult(w.Authorize(request.HoldReference, request.Amount, actor, now, times.Value)), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
        transaction.MapPost("decline", (
            Guid id, ClaimsPrincipal user, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => Task.FromResult(w.Decline(actor, now)), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
        transaction.MapPost("cancel", (
            Guid id, ClaimsPrincipal user, TransactionsDbContext context, DispenseOrders orders, TimeProvider clock, CancellationToken cancellationToken) =>
            ChangeAsync(id, user, context, clock, (w, actor, now) => orders.CancelAsync(w, actor, now, cancellationToken), cancellationToken))
            .RequireAuthorization(AccessPolicies.Provider)
            .RequireIdempotency<TransactionsDbContext>();
    }

    private static async Task<IResult> ClaimAsync(
        ClaimRequest request,
        [FromHeader(Name = "Idempotency-Key")] string idempotencyKey,
        ClaimsPrincipal user,
        IParticipantDirectory participants,
        IDeviceDirectory devices,
        ClaimedSessions claimedSessions,
        CancellationToken cancellationToken)
    {
        var provider = user.GetParticipantId();
        if (await participants.FindAsync(provider, cancellationToken) is not { IsActive: true })
        {
            return Suspended.ToProblem();
        }

        var result = await claimedSessions.ClaimAsync(request.Token, provider, request.CustomerRef, idempotencyKey, cancellationToken);

        if (!result.IsSuccess)
        {
            return result.Error.ToProblem();
        }

        // Only an existing device can open a session, and a device is never deleted.
        var withdrawal = result.Value;
        var device = (await devices.FindAsync(withdrawal.DeviceId, cancellationToken))!;

        return TypedResults.Ok(new ClaimResponse(
            withdrawal.Id, OperationType.Withdrawal, withdrawal.Amount, device.OperatorName, device.Address, withdrawal.ExpiresAt));
    }

    private static async Task<IResult> FindAsync(
        Guid id,
        ClaimsPrincipal user,
        TransactionsDbContext context,
        IDeviceDirectory devices,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var (transactionId, partner) = (new TransactionId(id), user.GetParticipantId());
        var withdrawal = await context.Withdrawals.AsNoTracking().SingleOrDefaultAsync(w => w.Id == transactionId, cancellationToken);
        var isParty = withdrawal is not null
            && (withdrawal.ProviderId == partner
                || (await devices.FindAsync(withdrawal.DeviceId, cancellationToken))?.OperatorId == partner);

        return isParty ? View(withdrawal!, clock) : NotFound.ToProblem();
    }

    /// <summary>One step under a row lock. A refused step may still save something, such as the expiration.</summary>
    private static async Task<IResult> ChangeAsync(
        Guid id,
        ClaimsPrincipal user,
        TransactionsDbContext context,
        TimeProvider clock,
        Func<WithdrawalTransaction, string, DateTimeOffset, Task<Result>> change,
        CancellationToken cancellationToken)
    {
        var withdrawal = await context.FindForUpdateAsync(new TransactionId(id), cancellationToken);
        if (withdrawal is null || withdrawal.ProviderId != user.GetParticipantId())
        {
            return NotFound.ToProblem();
        }

        var result = await change(withdrawal, $"client:{user.FindFirst("sub")!.Value}", clock.GetUtcNow());
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { ConstraintName: TransactionsDbContext.HoldIndex })
        {
            // Nothing has been saved, so there is no command for the device either.
            return HoldAlreadyUsed.ToProblem();
        }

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

    /// <summary>What the customer has to see before the consent, also where the cash will come out.</summary>
    private sealed record ClaimResponse(
        TransactionId TransactionId,
        OperationType OperationType,
        Money Amount,
        string OperatorName,
        string DeviceAddress,
        DateTimeOffset ExpiresAt);

    private sealed record TransactionResponse(TransactionId TransactionId, string Status, Money Amount);
}
