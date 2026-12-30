using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;

namespace CashBridge.BackOffice.Identity;

/// <summary>
/// The sessions of all signed-in employees. The browser gets only the identifier of its session. A restart ends the
/// sessions, and then the API signs the employee in again without asking for the password.
/// </summary>
internal sealed class StaffSessions(TimeProvider clock) : ITicketStore
{
    /// <summary>Leads from a user on an open screen to the session.</summary>
    private const string SessionClaim = "backoffice_session";

    private readonly ConcurrentDictionary<string, StaffSession> _sessions = new();

    public IReadOnlyCollection<StaffSession> All => [.. _sessions.Values];

    /// <summary>
    /// Null when the session has ended, for example in another tab. Also when somebody else has signed in there: the open
    /// screen still shows the previous person, so it must not act in the name of the new one.
    /// </summary>
    public StaffSession? Find(ClaimsPrincipal user) =>
        user.FindFirst(SessionClaim) is { } claim && Find(claim.Value) is { } session && PersonOf(session.Ticket.Principal) == PersonOf(user)
            ? session
            : null;

    /// <summary>Leaves the session that has replaced this one under the same identifier.</summary>
    public void End(StaffSession session) => _sessions.TryRemove(KeyValuePair.Create(session.Id, session));

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        foreach (var (key, session) in _sessions)
        {
            if (HasEnded(session))
            {
                _sessions.TryRemove(key, out _);
            }
        }

        var id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        ((ClaimsIdentity)ticket.Principal.Identity!).AddClaim(new Claim(SessionClaim, id));
        _sessions[id] = Create(id, ticket);

        return Task.FromResult(id);
    }

    /// <summary>Called when somebody signs in again before the previous session has ended.</summary>
    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        ((ClaimsIdentity)ticket.Principal.Identity!).AddClaim(new Claim(SessionClaim, key));
        _sessions[key] = Create(key, ticket);

        return Task.CompletedTask;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(Find(key)?.Ticket);

    public Task RemoveAsync(string key)
    {
        _sessions.TryRemove(key, out _);

        return Task.CompletedTask;
    }

    private StaffSession? Find(string id) => _sessions.TryGetValue(id, out var session) && !HasEnded(session) ? session : null;

    private static string? PersonOf(ClaimsPrincipal user) => user.FindFirst("sub")?.Value;

    private bool HasEnded(StaffSession session) => session.Ticket.Properties.ExpiresUtc <= clock.GetUtcNow();

    private StaffSession Create(string id, AuthenticationTicket ticket)
    {
        var tokens = new StaffTokens(
            Read("access_token"),
            Read("refresh_token"),
            DateTimeOffset.Parse(Read("expires_at"), CultureInfo.InvariantCulture));
        ticket.Properties.StoreTokens([]);

        return new StaffSession(id, ticket, tokens, clock.GetUtcNow());

        string Read(string name) => ticket.Properties.GetTokenValue(name)
            ?? throw new InvalidOperationException($"The API has not sent '{name}'.");
    }
}
