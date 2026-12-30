namespace CashBridge.SharedKernel.Persistence;

/// <summary>Proof that a handler has already processed an event. The primary key is the pair (event, handler).</summary>
internal sealed record InboxMessage(Guid EventId, string Handler, DateTimeOffset ProcessedAt);
