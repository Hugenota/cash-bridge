using Microsoft.AspNetCore.Authentication;

namespace CashBridge.BackOffice.Identity;

/// <summary>One login of an employee. It lives only in the memory of this server, together with the tokens.</summary>
internal sealed class StaffSession(string id, AuthenticationTicket ticket, StaffTokens tokens, DateTimeOffset startedAt)
{
    public string Id => id;

    public AuthenticationTicket Ticket => ticket;

    public DateTimeOffset StartedAt => startedAt;

    /// <summary>Replaced only by the owner of <see cref="Refreshing"/>.</summary>
    public StaffTokens Tokens { get; set; } = tokens;

    /// <summary>A refresh token works once, so all tabs of the employee wait for one refresh.</summary>
    public SemaphoreSlim Refreshing { get; } = new(1);
}

/// <summary>A class and not a record, so that no log can print the tokens.</summary>
internal sealed class StaffTokens(string access, string refresh, DateTimeOffset expiresAt)
{
    public string Access => access;

    public string Refresh => refresh;

    public DateTimeOffset ExpiresAt => expiresAt;
}
