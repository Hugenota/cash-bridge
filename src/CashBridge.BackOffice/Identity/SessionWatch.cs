namespace CashBridge.BackOffice.Identity;

/// <summary>What the API said about the session of one open screen. The layout listens and reacts for all pages.</summary>
internal sealed class SessionWatch
{
    public event Action? Changed;

    public SessionState State { get; private set; }

    public void Report(SessionState state)
    {
        if (State != state)
        {
            State = state;
            Changed?.Invoke();
        }
    }
}

internal enum SessionState
{
    Active,

    /// <summary>The employee has to sign in, and then comes back to the same page.</summary>
    Ended,

    /// <summary>The employee is signed in, but has no role any more. Signing in again would change nothing by itself.</summary>
    Refused,
}
