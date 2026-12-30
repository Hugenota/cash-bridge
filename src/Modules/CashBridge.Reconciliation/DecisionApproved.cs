using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;

namespace CashBridge.Reconciliation;

/// <summary>Two people agree. The event is saved with the approval, so the decision is carried out even after a crash.</summary>
[EventName("reconciliation.decision_approved")]
internal sealed record DecisionApproved(
    Guid CaseId,
    Guid ProposalId,
    TransactionId TransactionId,
    int TransactionVersion,
    WithdrawalDecisionKind Kind,
    Money? Dispensed,
    string Actor) : IIntegrationEvent;
