namespace CashBridge.Ui;

/// <summary>One line of the history of a transaction.</summary>
/// <param name="Status">The state after the event. It gives the color of the point.</param>
/// <param name="OccurredAt">When it happened.</param>
/// <param name="Title">What happened.</param>
/// <param name="Detail">Who did it, and more about it.</param>
public sealed record TransactionTimelineEntry(TransactionStatus Status, DateTimeOffset OccurredAt, string Title, string? Detail = null);
