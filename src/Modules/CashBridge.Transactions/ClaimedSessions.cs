using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CashBridge.Transactions;

/// <summary>
/// Turns a claimed session into a transaction. The session is claimed in the database transaction of another module,
/// so the process may stop between the two steps. The event about the claim then creates the missing transaction.
/// </summary>
[EventHandlerName("transactions.create_claimed_withdrawal")]
internal sealed class ClaimedSessions(ISessions sessions, TransactionsDbContext context, IOptions<WithdrawalTimes> times)
    : IIntegrationEventHandler<SessionClaimed>
{
    /// <summary>Must run inside a database transaction, as an endpoint with an idempotency key does.</summary>
    public async Task<Result<WithdrawalTransaction>> ClaimAsync(
        string token, ParticipantId providerId, string customerRef, string claimKey, CancellationToken cancellationToken)
    {
        var claim = await sessions.ClaimAsync(token, providerId, customerRef, claimKey, cancellationToken);

        return claim.IsSuccess ? await EnsureCreatedAsync(claim.Value, cancellationToken) : claim.Error;
    }

    public Task HandleAsync(SessionClaimed integrationEvent, CancellationToken cancellationToken) =>
        EnsureCreatedAsync(integrationEvent, cancellationToken);

    /// <summary>Returns the withdrawal of a claim and creates it when it is missing.</summary>
    public async Task<WithdrawalTransaction> EnsureCreatedAsync(SessionClaimed claim, CancellationToken cancellationToken)
    {
        // The request and the event may arrive at the same moment.
        await context.Database.LockAsync($"transactions:{claim.TransactionId.Value}", cancellationToken);
        if (await context.Withdrawals.SingleOrDefaultAsync(w => w.Id == claim.TransactionId, cancellationToken) is { } existing)
        {
            return existing;
        }

        var withdrawal = WithdrawalTransaction.From(claim, times.Value);
        context.Add(withdrawal);
        await context.SaveChangesAsync(cancellationToken);

        return withdrawal;
    }
}
