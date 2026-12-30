using System.Security.Claims;
using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Reconciliation;

/// <summary>
/// The queue of cases and the decision of two people. A request to change something repeats the version of the case that
/// the person has seen. It also covers the transaction, whose news may not have reached the case yet.
/// </summary>
internal static class AdminEndpoints
{
    private const int MaxPage = 1_000_000;
    private const int MaxPageSize = 100;

    private static readonly Error NotFound = new("case_not_found", "There is no such case.");
    private static readonly Error CaseChanged = new("case_changed", "The case has changed since you saw it. Look at it again.");
    private static readonly Error InvalidPage = new("invalid_request", "There is no such page.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var cases = endpoints.MapGroup("/admin/cases");
        cases.MapGet("", ListAsync).RequireAuthorization(AccessPolicies.AdminRead);
        cases.MapGet("{id:guid}", FindAsync).RequireAuthorization(AccessPolicies.AdminRead);

        MapStep<ProposalRequest>(cases, "propose", request => request.Version, (found, seen, request, employee, now) =>
            found.Propose(request.Decision, request.Dispensed, request.Justification, seen, employee, now));
        MapStep<VersionRequest>(cases, "take-back", request => request.Version, (found, _, _, employee, now) => found.TakeBack(employee, now));
        MapStep<RejectionRequest>(cases, "reject", request => request.Version, (found, _, request, employee, now) =>
            found.Reject(request.Reason, employee, now));
        MapStep<VersionRequest>(cases, "approve", request => request.Version, (found, seen, _, employee, now) => found.Approve(seen, employee, now));
    }

    private static void MapStep<TRequest>(
        RouteGroupBuilder cases,
        string name,
        Func<TRequest, string> version,
        Func<ReconciliationCase, DisputedWithdrawal, TRequest, Employee, DateTimeOffset, Result> step)
        where TRequest : class =>
        cases.MapPost($"{{id:guid}}/{name}", async Task<IResult> (
            Guid id,
            TRequest request,
            ClaimsPrincipal user,
            ReconciliationDbContext context,
            IWithdrawalDisputes withdrawals,
            IDeviceJournals journals,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            if (await context.FindForUpdateAsync(id, cancellationToken) is not { } found)
            {
                return NotFound.ToProblem();
            }

            var seen = await WithdrawalOfAsync(found, withdrawals, cancellationToken);
            if (version(request) != VersionOf(found, seen))
            {
                return CaseChanged.ToProblem();
            }

            var employee = new Employee(user.FindFirstValue("sub")!, user.FindFirstValue("name")!);
            var result = step(found, seen, request, employee, clock.GetUtcNow());
            if (!result.IsSuccess)
            {
                return result.Error.ToProblem();
            }

            await context.SaveChangesAsync(cancellationToken);

            return TypedResults.Ok(await ViewAsync(found, seen, journals, cancellationToken));
        })
        .RequireAuthorization(AccessPolicies.AdminDecide)
        .RequireIdempotency<ReconciliationDbContext>();

    /// <summary>Open cases start with the one that has waited longest, closed ones with the latest.</summary>
    private static async Task<IResult> ListAsync(
        ReconciliationDbContext context, CancellationToken cancellationToken, bool closed = false, int page = 1, int pageSize = 25)
    {
        if (page is < 1 or > MaxPage || pageSize is < 1 or > MaxPageSize)
        {
            return InvalidPage.ToProblem();
        }

        var matching = context.Cases.AsNoTracking().Where(c => c.Status == CaseStatus.Closed == closed);
        var ordered = closed
            ? matching.OrderByDescending(c => c.ClosedAt).ThenByDescending(c => c.Id)
            : matching.OrderBy(c => c.OpenedAt).ThenBy(c => c.Id);
        var items = await ordered.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new { c.Id, c.TransactionId, c.DeviceId, c.Reason, c.Status, c.Amount, c.OpenedAt, c.ClosedAt })
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new ListResponse(
            [.. items.Select(c => new CaseItem(
                c.Id, c.TransactionId, c.DeviceId, c.Reason.ToString(), c.Status.ToString(), c.Amount, c.OpenedAt, c.ClosedAt))],
            await matching.CountAsync(cancellationToken)));
    }

    private static async Task<IResult> FindAsync(
        Guid id,
        ReconciliationDbContext context,
        IWithdrawalDisputes withdrawals,
        IDeviceJournals journals,
        CancellationToken cancellationToken)
    {
        // One statement reads everything, so the version always belongs to what the person sees.
        var found = await context.Cases.AsNoTracking().AsSingleQuery()
            .Include(c => c.Evidence).Include(c => c.Proposals)
            .SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

        return found is null
            ? NotFound.ToProblem()
            : TypedResults.Ok(await ViewAsync(
                found, await WithdrawalOfAsync(found, withdrawals, cancellationToken), journals, cancellationToken));
    }

    private static async Task<DisputedWithdrawal> WithdrawalOfAsync(
        ReconciliationCase found, IWithdrawalDisputes withdrawals, CancellationToken cancellationToken) =>
        await withdrawals.FindAsync(found.TransactionId, cancellationToken)
            ?? throw new InvalidOperationException($"Case {found.Id} is about the unknown transaction {found.TransactionId.Value}.");

    private static string VersionOf(ReconciliationCase found, DisputedWithdrawal seen) => FormattableString.Invariant($"{found.Version}.{seen.Version}");

    private static async Task<CaseDetails> ViewAsync(
        ReconciliationCase found, DisputedWithdrawal seen, IDeviceJournals journals, CancellationToken cancellationToken)
    {
        var journal = seen.CommandId is { } command ? await journals.FindAsync(command, cancellationToken) : null;

        return new CaseDetails(
            found.Id,
            found.TransactionId,
            found.DeviceId,
            seen.ProviderId,
            found.Reason.ToString(),
            found.Status.ToString(),
            VersionOf(found, seen),
            found.Amount,
            found.OpenedAt,
            found.ClosedAt,
            found.DecisionId,
            found.JournalSequence,
            found.Status is CaseStatus.Open ? ReconciliationCase.AllowedDecisions(seen.Status) : [],
            new PlatformView(seen.Status.ToString(), seen.CommandId, seen.IsClaimed, seen.Dispensed, seen.Retracted),
            journal is null ? null : new JournalView(
                journal.IsIntact,
                seen.IsClaimed && journal.Entries.Count == 0,
                [.. journal.Entries.Select(entry => new JournalEntryView(
                    entry.Sequence, entry.Type, entry.Dispensed, entry.Retracted, entry.ReceivedAt))]),
            new BankView(seen.HoldReference, seen.Held, seen.Captured, seen.Refusal),
            [.. found.Evidence.OrderBy(evidence => evidence.Number).Select(evidence => new EvidenceView(
                evidence.Number, evidence.Reason, evidence.TransactionSequence, evidence.Detail, evidence.OccurredAt))],
            [.. found.Proposals.OrderBy(proposal => proposal.CreatedAt).ThenBy(proposal => proposal.Id).Select(proposal => new ProposalView(
                proposal.Id,
                proposal.Kind,
                proposal.Dispensed,
                proposal.Justification,
                proposal.Status.ToString(),
                proposal.AuthorId,
                proposal.AuthorName,
                proposal.CreatedAt,
                proposal.EndedById,
                proposal.EndedByName,
                proposal.EndedAt,
                proposal.EndReason))]);
    }

    private sealed record VersionRequest(string Version);

    private sealed record RejectionRequest(string Version, string Reason);

    private sealed record ProposalRequest(string Version, WithdrawalDecisionKind Decision, string Justification, Money? Dispensed = null);

    private sealed record ListResponse(IReadOnlyList<CaseItem> Items, int Total);

    private sealed record CaseItem(
        Guid Id,
        TransactionId TransactionId,
        DeviceId DeviceId,
        string Reason,
        string Status,
        Money Amount,
        DateTimeOffset OpenedAt,
        DateTimeOffset? ClosedAt);

    /// <summary>Three sources side by side. An amount that nobody knows is null, never zero.</summary>
    private sealed record CaseDetails(
        Guid Id,
        TransactionId TransactionId,
        DeviceId DeviceId,
        ParticipantId ProviderId,
        string Reason,
        string Status,
        string Version,
        Money Amount,
        DateTimeOffset OpenedAt,
        DateTimeOffset? ClosedAt,
        Guid? DecisionId,
        long? JournalSequence,
        IReadOnlyList<WithdrawalDecisionKind> AllowedDecisions,
        PlatformView Platform,
        JournalView? Journal,
        BankView Bank,
        IReadOnlyList<EvidenceView> Evidence,
        IReadOnlyList<ProposalView> Proposals);

    private sealed record PlatformView(string TransactionStatus, Guid? CommandId, bool IsClaimed, Money? Dispensed, Money? Retracted);

    /// <summary>
    /// <paramref name="IsTraceMissing"/>: the device took the command over, but its journal says nothing about it. The entries
    /// are late, or the journal is an old copy. Either way it is no proof that the cash stayed inside.
    /// </summary>
    private sealed record JournalView(bool IsIntact, bool IsTraceMissing, IReadOnlyList<JournalEntryView> Entries);

    private sealed record JournalEntryView(long Sequence, string Type, Money? Dispensed, Money? Retracted, DateTimeOffset ReceivedAt);

    private sealed record BankView(string? HoldReference, Money? Held, Money? Captured, string? Refusal);

    private sealed record EvidenceView(int Number, string Reason, int? TransactionSequence, string? Detail, DateTimeOffset OccurredAt);

    private sealed record ProposalView(
        Guid Id,
        WithdrawalDecisionKind Decision,
        Money? Dispensed,
        string Justification,
        string Status,
        string AuthorId,
        string AuthorName,
        DateTimeOffset CreatedAt,
        string? EndedById,
        string? EndedByName,
        DateTimeOffset? EndedAt,
        string? EndReason);
}
