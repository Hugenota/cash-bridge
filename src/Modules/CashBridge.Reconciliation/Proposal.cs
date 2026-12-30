using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Reconciliation;

internal enum ProposalStatus
{
    Waiting,

    /// <summary>Its author has taken it back.</summary>
    Withdrawn,

    /// <summary>Another person has turned it down.</summary>
    Rejected,

    /// <summary>Another person has approved it.</summary>
    Approved,

    /// <summary>New evidence came first, so the decision was never carried out.</summary>
    Outdated,
}

/// <summary>An employee, as the token of the BackOffice describes them. Only the identifier tells people apart.</summary>
internal sealed record Employee(string Id, string Name);

/// <summary>
/// What one person wants to do and why. Its identifier is also the identifier of the decision, so the decision is carried
/// out once. The content never changes, and the database makes sure that nobody approves their own proposal.
/// </summary>
internal sealed class Proposal
{
    public required Guid Id { get; init; }

    public required Guid CaseId { get; init; }

    public required WithdrawalDecisionKind Kind { get; init; }

    public Money? Dispensed { get; init; }

    public required string Justification { get; init; }

    /// <summary>The version of the transaction that the author has seen.</summary>
    public required int TransactionVersion { get; init; }

    public required string AuthorId { get; init; }

    public required string AuthorName { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public ProposalStatus Status { get; private set; }

    /// <summary>Who has ended the waiting. Null when new evidence did.</summary>
    public string? EndedById { get; private set; }

    public string? EndedByName { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>Why it was turned down.</summary>
    public string? EndReason { get; private set; }

    public void End(ProposalStatus status, Employee employee, DateTimeOffset now, string? reason = null) =>
        (Status, EndedById, EndedByName, EndedAt, EndReason) = (status, employee.Id, employee.Name, now, reason);

    /// <summary>An approval stays visible, because the person did approve it.</summary>
    public void Outdate(DateTimeOffset now) => (Status, EndedAt) = (ProposalStatus.Outdated, EndedAt ?? now);
}
