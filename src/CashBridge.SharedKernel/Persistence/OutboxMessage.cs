namespace CashBridge.SharedKernel.Persistence;

internal enum OutboxStatus
{
    Pending,
    Processed,
    Dead,
}

/// <summary>An event waiting for delivery, stored in the same transaction as the change that caused it.</summary>
internal sealed class OutboxMessage
{
    private const int MaxAttempts = 10;

    public required Guid Id { get; init; }

    public required string EventName { get; init; }

    public required string Payload { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required DateTimeOffset NextAttemptAt { get; set; }

    public OutboxStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>Only the exception type. A message could contain data that must not be stored.</summary>
    public string? LastError { get; private set; }

    public void MarkProcessed(DateTimeOffset now)
    {
        Attempts++;
        Status = OutboxStatus.Processed;
        ProcessedAt = now;
    }

    /// <summary>Schedules the next attempt after 2, 4, 8... seconds, or gives up after the last one.</summary>
    public void MarkFailed(Exception exception, DateTimeOffset now)
    {
        Attempts++;
        LastError = exception.GetType().Name;
        if (Attempts == MaxAttempts)
        {
            Status = OutboxStatus.Dead;
        }
        else
        {
            NextAttemptAt = now.AddSeconds(1 << Attempts);
        }
    }
}
