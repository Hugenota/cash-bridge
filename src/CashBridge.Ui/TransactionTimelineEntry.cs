namespace CashBridge.Ui;

/// <summary>One line of a history.</summary>
/// <param name="Tone">Gives the color of the point.</param>
/// <param name="OccurredAt">When it happened.</param>
/// <param name="Title">What happened.</param>
/// <param name="Detail">Who did it, and more about it.</param>
public sealed record TransactionTimelineEntry(ResultTone Tone, DateTimeOffset OccurredAt, string Title, string? Detail = null)
{
    /// <summary>What a person wrote. It has an element of its own, so it cannot rearrange the text next to it.</summary>
    public string? Quote { get; init; }

    /// <summary>For a line that has changed the state of a transaction.</summary>
    public TransactionTimelineEntry(TransactionStatus status, DateTimeOffset occurredAt, string title, string? detail = null)
        : this(StatusAppearance.ToneOf(status), occurredAt, title, detail)
    {
    }
}
