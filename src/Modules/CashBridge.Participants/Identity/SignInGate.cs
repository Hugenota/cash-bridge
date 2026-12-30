using System.Threading.RateLimiting;

namespace CashBridge.Participants.Identity;

/// <summary>
/// Lets only some people sign in at the same moment. Attempts with one name wait for each other, and each of them holds a
/// connection to the database, so any number of them would leave no connection for the rest of the API.
/// </summary>
internal sealed class SignInGate : IDisposable
{
    /// <summary>In one instance of the API. Far below the size of its connection pool, which is 100.</summary>
    public const int Places = 10;

    private readonly ConcurrencyLimiter _limiter = new(new() { PermitLimit = Places, QueueLimit = 0 });

    /// <summary>Never waits. The caller disposes the lease, which gives the place back.</summary>
    public RateLimitLease Enter() => _limiter.AttemptAcquire();

    public void Dispose() => _limiter.Dispose();
}
