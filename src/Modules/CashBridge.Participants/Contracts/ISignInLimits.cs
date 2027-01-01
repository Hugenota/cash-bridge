using Microsoft.AspNetCore.Http;

namespace CashBridge.Participants.Contracts;

/// <summary>What the limits of requests have to know about signing in.</summary>
public interface ISignInLimits
{
    /// <summary>
    /// True when the BackOffice itself asks for tokens, which its secret proves. The form has to be read before. Works
    /// without the database, because the limits protect it.
    /// </summary>
    bool IsTokenRequestOfBackOffice(HttpRequest request);

    /// <summary>Shows the login page with the reason when a password was sent, and otherwise does nothing.</summary>
    Task ExplainAsync(HttpContext http);
}
