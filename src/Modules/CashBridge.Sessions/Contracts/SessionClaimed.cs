using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Sessions.Contracts;

/// <summary>
/// A provider has claimed a session. The identifier of the transaction is assigned here, so the caller and
/// the handler of this event always create the same transaction.
/// </summary>
[EventName("sessions.claimed")]
public sealed record SessionClaimed(
    SessionId SessionId,
    TransactionId TransactionId,
    DeviceId DeviceId,
    ParticipantId ProviderId,
    OperationType OperationType,
    Money Amount,
    DateTimeOffset ClaimedAt) : IIntegrationEvent;
