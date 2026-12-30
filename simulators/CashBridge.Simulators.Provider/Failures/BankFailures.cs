namespace CashBridge.Simulators.Provider.Failures;

/// <summary>What can go wrong on purpose. Each one happens once, at the next opportunity, and only a timeout can last.</summary>
internal enum BankFailure
{
    /// <summary>
    /// The next operation gets no answer, whether it was performed or not. CashBridge finds out by itself what happened to one
    /// operation, so an unclear state needs seconds: the bank then answers nothing about operations until they pass.
    /// </summary>
    Timeout,

    /// <summary>The next capture is refused for good, although the hold is fine.</summary>
    RejectCapture,

    /// <summary>The next consent is sent to CashBridge twice.</summary>
    DuplicateCallback,

    /// <summary>The next operation is performed at once, but its answer comes late.</summary>
    Slow,
}

/// <param name="IsPerformed">Timeout: whether the bank does what it was asked for. True when missing.</param>
/// <param name="NewKey">Duplicate: whether the second consent looks like another request. False when missing.</param>
/// <param name="Seconds">Slow: how late, 3 seconds when missing. Timeout: how long the silence lasts, one operation when missing.</param>
internal sealed record FailureSettings(bool? IsPerformed, bool? NewKey, int? Seconds);

/// <summary>
/// Failures for demonstrations and tests. They live here and not in the platform, which only meets their effects. Nothing is
/// stored, so a restart of the process ends all of them.
/// </summary>
internal sealed class BankFailures(TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<BankFailure, FailureSettings> _armed = [];
    private DateTimeOffset? _silentUntil;

    /// <summary>The failures that have not happened yet, and the silence that still lasts.</summary>
    public IReadOnlyDictionary<string, FailureSettings> Armed
    {
        get
        {
            lock (_lock)
            {
                EndSilence();

                return _armed.ToDictionary(failure => failure.Key.ToString(), failure => failure.Value);
            }
        }
    }

    public void Arm(BankFailure failure, FailureSettings settings)
    {
        lock (_lock)
        {
            _armed[failure] = settings;
            if (failure == BankFailure.Timeout)
            {
                _silentUntil = null;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _armed.Clear();
            _silentUntil = null;
        }
    }

    /// <summary>Returns the settings when the failure should happen now. The next call finds nothing.</summary>
    public FailureSettings? Take(BankFailure failure)
    {
        lock (_lock)
        {
            return _armed.Remove(failure, out var settings) ? settings : null;
        }
    }

    /// <summary>Like <see cref="Take"/> for a timeout, but one with seconds stays until they pass. They start with this operation.</summary>
    public FailureSettings? TakeTimeout()
    {
        lock (_lock)
        {
            EndSilence();
            if (!_armed.TryGetValue(BankFailure.Timeout, out var settings))
            {
                return null;
            }

            if (settings.Seconds is { } seconds)
            {
                _silentUntil ??= clock.GetUtcNow().AddSeconds(seconds);
            }
            else
            {
                _armed.Remove(BankFailure.Timeout);
            }

            return settings;
        }
    }

    /// <summary>Whether questions about operations stay without an answer too.</summary>
    public bool IsSilent
    {
        get
        {
            lock (_lock)
            {
                EndSilence();

                return _silentUntil is not null;
            }
        }
    }

    private void EndSilence()
    {
        if (_silentUntil <= clock.GetUtcNow())
        {
            _silentUntil = null;
            _armed.Remove(BankFailure.Timeout);
        }
    }
}
