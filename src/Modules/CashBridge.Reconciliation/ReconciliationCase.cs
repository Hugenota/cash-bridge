using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Reconciliation;

/// <summary>
/// One matter about one transaction, with everything that has to be looked at and everything that was proposed. The
/// caller loads it with a row lock, so two steps never happen at the same time. The case never moves funds: it only asks
/// the module Transactions to carry out what two people have agreed on.
/// </summary>
internal sealed class ReconciliationCase : AggregateRoot
{
    public const int MinTextLength = 10;
    public const int MaxTextLength = 500;

    private static readonly Error InvalidDecision = new(
        "invalid_decision", "This decision is not possible here, or its amount is not between zero and the amount of the withdrawal.");

    private static readonly Error InvalidText =
        new("invalid_justification", $"Explain it in {MinTextLength} to {MaxTextLength} characters.");

    private static readonly Error CaseChanged =
        new("case_changed", "The case has changed since you saw it. Look at it again.");

    private static readonly Error OwnProposal = new("own_proposal", "Somebody else has to look at your proposal.");

    private static readonly Error ForeignProposal = new("foreign_proposal", "Only its author can take a proposal back.");

    private readonly List<CaseEvidence> _evidence = [];
    private readonly List<Proposal> _proposals = [];

    private ReconciliationCase()
    {
    }

    public Guid Id { get; private init; }

    public TransactionId TransactionId { get; private init; }

    public DeviceId DeviceId { get; private init; }

    public Money Amount { get; private init; }

    /// <summary>Why the case was opened. Later reasons are in the evidence.</summary>
    public ReconciliationReason Reason { get; private init; }

    public CaseStatus Status { get; private set; }

    public DateTimeOffset OpenedAt { get; private init; }

    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>The decision that closed the case, or null when a signed result did.</summary>
    public Guid? DecisionId { get; private set; }

    /// <summary>The entry in the journal of the device that closed the case.</summary>
    public long? JournalSequence { get; private set; }

    /// <summary>Changes with every step, so nobody decides on what they have not seen.</summary>
    public int Version { get; private set; }

    /// <summary>The last line of the history of the transaction that belongs to this case.</summary>
    public int TransactionSequence { get; private set; }

    public IReadOnlyList<CaseEvidence> Evidence => _evidence;

    public IReadOnlyList<Proposal> Proposals => _proposals;

    /// <summary>The proposal that people are talking about now.</summary>
    public Proposal? Current => _proposals.SingleOrDefault(proposal => proposal.Status is ProposalStatus.Waiting or ProposalStatus.Approved);

    public static ReconciliationCase Open(DisputedWithdrawal withdrawal, WithdrawalDisputed dispute)
    {
        var opened = new ReconciliationCase
        {
            Id = Guid.CreateVersion7(),
            TransactionId = withdrawal.Id,
            DeviceId = withdrawal.DeviceId,
            Amount = withdrawal.Amount,
            Reason = dispute.Reason,
            OpenedAt = dispute.OccurredAt,
        };
        opened.Add(dispute);

        return opened;
    }

    /// <summary>What can still be decided about a withdrawal in this status.</summary>
    public static IReadOnlyList<WithdrawalDecisionKind> AllowedDecisions(WithdrawalStatus status) =>
        status is WithdrawalStatus.ReconciliationRequired
            ? [WithdrawalDecisionKind.CashDispensed, WithdrawalDecisionKind.NothingDispensed, WithdrawalDecisionKind.SettledOutside]
            : [WithdrawalDecisionKind.SettledOutside];

    public void Add(WithdrawalDisputed dispute)
    {
        TransactionSequence = Math.Max(TransactionSequence, dispute.Sequence);
        Add(dispute.Reason.ToString(), dispute.Sequence, null, dispute.OccurredAt);
    }

    public void AddBrokenJournal(string reason, long fromSequence, DateTimeOffset now) =>
        Add(CaseEvidence.JournalBroken, null, $"{reason} {fromSequence}", now);

    /// <summary>Closes the case unless something newer than the settlement still waits for a person.</summary>
    public void Settle(DisputeSettled settlement)
    {
        if (Status is CaseStatus.Closed || TransactionSequence > settlement.Sequence)
        {
            return;
        }

        if (Current is { } proposal && proposal.Id != settlement.DecisionId)
        {
            proposal.Outdate(settlement.OccurredAt);
        }

        (Status, ClosedAt, DecisionId, JournalSequence) =
            (CaseStatus.Closed, settlement.OccurredAt, settlement.DecisionId, settlement.JournalSequence);
        Version++;
    }

    public Result Propose(
        WithdrawalDecisionKind kind, Money? dispensed, string justification, DisputedWithdrawal seen, Employee author, DateTimeOffset now)
    {
        if (Status is not CaseStatus.Open)
        {
            return CaseChanged;
        }

        if (!AllowedDecisions(seen.Status).Contains(kind) || !IsAmountValid(kind, dispensed))
        {
            return InvalidDecision;
        }

        if (Clean(justification) is not { } text)
        {
            return InvalidText;
        }

        _proposals.Add(new Proposal
        {
            Id = Guid.CreateVersion7(),
            CaseId = Id,
            Kind = kind,
            Dispensed = dispensed,
            Justification = text,
            TransactionVersion = seen.Version,
            AuthorId = author.Id,
            AuthorName = author.Name,
            CreatedAt = now,
        });
        MoveTo(CaseStatus.Proposed);

        return Result.Success;
    }

    public Result TakeBack(Employee employee, DateTimeOffset now)
    {
        if (Status is not CaseStatus.Proposed)
        {
            return CaseChanged;
        }

        if (Current!.AuthorId != employee.Id)
        {
            return ForeignProposal;
        }

        Current!.End(ProposalStatus.Withdrawn, employee, now);
        MoveTo(CaseStatus.Open);

        return Result.Success;
    }

    public Result Reject(string reason, Employee employee, DateTimeOffset now)
    {
        if (CanJudge(employee) is { IsSuccess: false } refusal)
        {
            return refusal;
        }

        if (Clean(reason) is not { } text)
        {
            return InvalidText;
        }

        Current!.End(ProposalStatus.Rejected, employee, now, text);
        MoveTo(CaseStatus.Open);

        return Result.Success;
    }

    /// <summary>The second pair of eyes. The transaction itself is changed later, by the handler of the event.</summary>
    public Result Approve(DisputedWithdrawal seen, Employee employee, DateTimeOffset now)
    {
        if (CanJudge(employee) is { IsSuccess: false } refusal)
        {
            return refusal;
        }

        var proposal = Current!;
        if (proposal.TransactionVersion != seen.Version)
        {
            return CaseChanged;
        }

        proposal.End(ProposalStatus.Approved, employee, now);
        MoveTo(CaseStatus.Approved);
        Raise(new DecisionApproved(
            Id, proposal.Id, TransactionId, proposal.TransactionVersion, proposal.Kind, proposal.Dispensed, $"staff:{employee.Id}"));

        return Result.Success;
    }

    /// <summary>The transaction has moved on in the meantime, so the approved decision was not carried out.</summary>
    public void Reopen(Guid proposalId, DateTimeOffset now)
    {
        if (Status is CaseStatus.Approved && Current!.Id == proposalId)
        {
            Current!.Outdate(now);
            MoveTo(CaseStatus.Open);
        }
    }

    private Result CanJudge(Employee employee) =>
        Status is not CaseStatus.Proposed ? CaseChanged
        : Current!.AuthorId == employee.Id ? OwnProposal
        : Result.Success;

    private bool IsAmountValid(WithdrawalDecisionKind kind, Money? dispensed) => kind is WithdrawalDecisionKind.CashDispensed
        ? dispensed is { MinorUnits: > 0 } amount && amount.Currency == Amount.Currency && amount <= Amount
        : dispensed is null;

    /// <summary>Returns null for a text that is too short, too long, or not a text. New lines are fine.</summary>
    private static string? Clean(string text)
    {
        var trimmed = text.Trim();

        return trimmed.Length is >= MinTextLength and <= MaxTextLength
            && trimmed.EnumerateRunes().All(rune => rune != System.Text.Rune.ReplacementChar)
            && trimmed.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t')
            ? trimmed
            : null;
    }

    /// <summary>Whoever has proposed or read something did not know this, so the talk starts again.</summary>
    private void Add(string reason, int? sequence, string? detail, DateTimeOffset occurredAt)
    {
        _evidence.Add(new CaseEvidence
        {
            CaseId = Id,
            Number = _evidence.Count + 1,
            Reason = reason,
            TransactionSequence = sequence,
            Detail = detail,
            OccurredAt = occurredAt,
        });
        if (Status is CaseStatus.Proposed)
        {
            Current!.Outdate(occurredAt);
            Status = CaseStatus.Open;
        }

        Version++;
    }

    private void MoveTo(CaseStatus status)
    {
        Status = status;
        Version++;
    }
}
