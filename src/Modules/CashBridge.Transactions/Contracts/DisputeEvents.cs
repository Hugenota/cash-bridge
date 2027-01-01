using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Transactions.Contracts;

/// <summary>
/// Something about a withdrawal needs a person. It may happen in any status, also after the end, and many times.
/// <paramref name="Sequence"/> is the line of the history that says it.
/// </summary>
[EventName("transactions.withdrawal_disputed")]
public sealed record WithdrawalDisputed(
    TransactionId TransactionId, int Sequence, ReconciliationReason Reason, DateTimeOffset OccurredAt) : IIntegrationEvent;

/// <summary>
/// Everything in the history before <paramref name="Sequence"/> is explained: by the decision <paramref name="DecisionId"/>,
/// or by a signed result when it is null. <paramref name="JournalSequence"/> is the entry in the journal of the device that
/// proves the result.
/// </summary>
[EventName("transactions.dispute_settled")]
public sealed record DisputeSettled(
    TransactionId TransactionId, int Sequence, Guid? DecisionId, long? JournalSequence, DateTimeOffset OccurredAt) : IIntegrationEvent;
