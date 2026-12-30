using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

/// <summary>
/// What the staff can see. Every response is a closed list of fields, and the names of devices and participants are not
/// among them, because the BackOffice reads them from the modules that own them.
/// </summary>
internal static class AdminEndpoints
{
    private static readonly Error NotFound = new("transaction_not_found", "There is no such transaction.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var transactions = endpoints.MapGroup("/admin/transactions").RequireAuthorization(AccessPolicies.AdminRead);
        transactions.MapGet("", ListAsync);
        transactions.MapGet("counts", CountAsync);
        transactions.MapGet("{id:guid}", FindAsync);
    }

    private static async Task<IResult> ListAsync(
        HttpRequest request, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        var parsed = TransactionListQuery.Parse(request.Query);
        if (!parsed.IsSuccess)
        {
            return parsed.Error.ToProblem();
        }

        var (query, now) = (parsed.Value, clock.GetUtcNow());
        var matching = query.Filter(context, now);
        var items = await query.Page(matching)
            .Select(w => new
            {
                w.Id,
                w.Status,
                w.ExpiresAt,
                w.Amount,
                w.DispensedAmount,
                w.DeviceId,
                w.ProviderId,
                w.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new ListResponse(
            [.. items.Select(w => new TransactionItem(
                w.Id,
                WithdrawalTransaction.StatusAt(w.Status, w.ExpiresAt, now).ToString(),
                w.Amount,
                w.DispensedAmount,
                w.DeviceId,
                w.ProviderId,
                w.CreatedAt))],
            await matching.CountAsync(cancellationToken)));
    }

    /// <summary>Every status is in the response, also one without any transaction.</summary>
    private static async Task<IResult> CountAsync(
        HttpRequest request, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        var parsed = TransactionListQuery.ParsePeriod(request.Query);
        if (!parsed.IsSuccess)
        {
            return parsed.Error.ToProblem();
        }

        var now = clock.GetUtcNow();
        var found = await parsed.Value.Filter(context, now)
            .GroupBy(w => new { w.Status, IsLate = w.ExpiresAt <= now })
            .Select(group => new { group.Key.Status, group.Key.IsLate, Count = group.Count() })
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new CountsResponse(Enum.GetValues<WithdrawalStatus>().ToDictionary(
            status => status.ToString(),
            status => found
                .Where(row => WithdrawalTransaction.StatusAt(row.Status, row.IsLate ? now : DateTimeOffset.MaxValue, now) == status)
                .Sum(row => row.Count))));
    }

    private static async Task<IResult> FindAsync(
        Guid id, TransactionsDbContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        // One statement reads both, so the history always agrees with the status.
        var transactionId = new TransactionId(id);
        var withdrawal = await context.Withdrawals.AsNoTracking().AsSingleQuery()
            .Include(w => w.History)
            .SingleOrDefaultAsync(w => w.Id == transactionId, cancellationToken);

        return withdrawal is null
            ? NotFound.ToProblem()
            : TypedResults.Ok(new TransactionDetails(
                withdrawal.Id,
                withdrawal.StatusAt(clock.GetUtcNow()).ToString(),
                withdrawal.Amount,
                withdrawal.DispensedAmount,
                withdrawal.RetractedAmount,
                withdrawal.DeviceId,
                withdrawal.ProviderId,
                withdrawal.CreatedAt,
                withdrawal.ExpiresAt,
                withdrawal.HoldReference,
                withdrawal.CommandId,
                withdrawal.ClaimDeadline,
                withdrawal.ProviderOperationId,
                withdrawal.ProviderAttempts,
                withdrawal.NextProviderAttemptAt,
                withdrawal.ReconciliationReason?.ToString(),
                [.. withdrawal.History.OrderBy(entry => entry.Sequence).Select(entry => new HistoryEntry(
                    entry.Sequence,
                    entry.Name,
                    entry.From.ToString(),
                    entry.To.ToString(),
                    entry.Actor,
                    entry.OccurredAt,
                    entry.Amount,
                    entry.Reason,
                    entry.Retracted,
                    entry.JournalSequence))]));
    }

    private sealed record ListResponse(IReadOnlyList<TransactionItem> Items, int Total);

    private sealed record CountsResponse(IReadOnlyDictionary<string, int> Counts);

    /// <summary>The dispensed amount is null as long as nobody knows it. It is never replaced with zero.</summary>
    private sealed record TransactionItem(
        TransactionId Id,
        string Status,
        Money Amount,
        Money? DispensedAmount,
        DeviceId DeviceId,
        ParticipantId ProviderId,
        DateTimeOffset CreatedAt);

    private sealed record TransactionDetails(
        TransactionId Id,
        string Status,
        Money Amount,
        Money? DispensedAmount,
        Money? RetractedAmount,
        DeviceId DeviceId,
        ParticipantId ProviderId,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt,
        string? HoldReference,
        Guid? CommandId,
        DateTimeOffset? ClaimDeadline,
        Guid? ProviderOperationId,
        int ProviderAttempts,
        DateTimeOffset? NextProviderAttemptAt,
        string? ReconciliationReason,
        IReadOnlyList<HistoryEntry> History);

    private sealed record HistoryEntry(
        int Sequence,
        string Name,
        string From,
        string To,
        string Actor,
        DateTimeOffset OccurredAt,
        Money? Amount,
        string? Reason,
        Money? Retracted,
        long? JournalSequence);
}
