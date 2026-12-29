using CashBridge.SharedKernel;

namespace CashBridge.Sessions;

/// <summary>How many unknown tokens a provider has sent in one minute. There is one row for each provider.</summary>
internal sealed class FailedClaims
{
    /// <summary>
    /// A scanned code is always a real token, even when it has expired. Unknown tokens mean guessing or a broken
    /// application, so the limit does not affect customers who are too late.
    /// </summary>
    public const int LimitPerMinute = 20;

    public required ParticipantId ProviderId { get; init; }

    public required DateTimeOffset Minute { get; init; }

    public required int Count { get; init; }

    public static DateTimeOffset MinuteOf(DateTimeOffset time) => new(time.Ticks - (time.Ticks % TimeSpan.TicksPerMinute), time.Offset);
}
