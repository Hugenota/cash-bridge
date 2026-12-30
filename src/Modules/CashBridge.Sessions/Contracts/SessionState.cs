using CashBridge.SharedKernel;

namespace CashBridge.Sessions.Contracts;

/// <summary>A session as its own device may see it.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="IsOpen">The code can still be claimed. False also when it has expired or a newer code has replaced it.</param>
/// <param name="ExpiresAt">The deadline for scanning the code.</param>
/// <param name="Claim">The claim, or null when nobody has claimed the session.</param>
public sealed record SessionState(SessionId SessionId, bool IsOpen, DateTimeOffset ExpiresAt, SessionClaimed? Claim);
