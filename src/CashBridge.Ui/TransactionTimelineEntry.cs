namespace CashBridge.Ui;

/// <summary>One state change of a transaction.</summary>
public sealed record TransactionTimelineEntry(TransactionStatus Status, DateTimeOffset OccurredAt);
