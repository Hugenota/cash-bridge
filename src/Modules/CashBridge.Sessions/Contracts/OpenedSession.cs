using CashBridge.SharedKernel;

namespace CashBridge.Sessions.Contracts;

/// <summary>
/// A new session. <see cref="QrContent"/> contains the only copy of the token. This is not a record,
/// because the text form of a record would put the token in a log.
/// </summary>
public sealed class OpenedSession(SessionId sessionId, string qrContent, DateTimeOffset expiresAt)
{
    public SessionId SessionId { get; } = sessionId;

    public string QrContent { get; } = qrContent;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}
