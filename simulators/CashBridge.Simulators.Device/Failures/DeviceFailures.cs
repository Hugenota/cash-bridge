using CashBridge.Simulators.Device.Cash;

namespace CashBridge.Simulators.Device.Failures;

/// <summary>What can go wrong on purpose. Each one meets the next withdrawal that pays out, and only that one.</summary>
internal enum DeviceFailure
{
    /// <summary>The connection is lost right after the cash has left, and comes back after a time or when somebody asks.</summary>
    DisconnectAfterDispense,

    /// <summary>No note leaves the device.</summary>
    JamBeforeDispense,

    /// <summary>Only a part of the notes leaves the device.</summary>
    PartialDispense,

    /// <summary>The server gets the result twice at the same time.</summary>
    DuplicateResult,

    /// <summary>The server gets the result, and everything after it, only after a time.</summary>
    LateResult,

    /// <summary>The customer leaves notes in the slot, and the device takes them back.</summary>
    CashRetracted,
}

/// <param name="Amount">Partial: how much leaves the device at most, half when missing. Retracted: how much comes back at most, all when missing.</param>
/// <param name="Seconds">Disconnect: how long, without an end when missing. Late: how much later, 100 seconds when missing.</param>
internal sealed record FailureSettings(long? Amount, int? Seconds);

/// <summary>Everything that somebody has asked for, for a person or a screen.</summary>
/// <param name="Armed">What has not happened yet.</param>
/// <param name="IsDisconnected">Whether the connection is cut now.</param>
/// <param name="DisconnectedUntil">When the connection comes back. Null also when it stays cut until somebody asks for it.</param>
/// <param name="ResultsWaitUntil">When the late result may be sent.</param>
internal sealed record FailureStatus(
    IReadOnlyDictionary<string, FailureSettings> Armed, bool IsDisconnected, DateTimeOffset? DisconnectedUntil, DateTimeOffset? ResultsWaitUntil);

/// <summary>
/// Failures for demonstrations and tests. They live here and not in the platform, which only meets their effects. Nothing is
/// stored, so a restart of the process ends all of them.
/// </summary>
internal sealed class DeviceFailures(TimeProvider clock)
{
    /// <summary>Later than the platform waits for a report.</summary>
    private const int DefaultDelay = 100;

    private readonly Lock _lock = new();
    private readonly Dictionary<DeviceFailure, FailureSettings> _armed = [];
    private Dictionary<DeviceFailure, FailureSettings> _current = [];
    private DateTimeOffset? _disconnectedUntil;
    private DateTimeOffset? _resultsWaitUntil;
    private bool _isResultDoubled;

    public FailureStatus Status
    {
        get
        {
            lock (_lock)
            {
                return new FailureStatus(
                    _armed.ToDictionary(failure => failure.Key.ToString(), failure => failure.Value),
                    IsWaiting(_disconnectedUntil),
                    IsWaiting(_disconnectedUntil) && _disconnectedUntil != DateTimeOffset.MaxValue ? _disconnectedUntil : null,
                    IsWaiting(_resultsWaitUntil) ? _resultsWaitUntil : null);
            }
        }
    }

    public bool IsDisconnected
    {
        get
        {
            lock (_lock)
            {
                return IsWaiting(_disconnectedUntil);
            }
        }
    }

    public bool AreResultsLate
    {
        get
        {
            lock (_lock)
            {
                return IsWaiting(_resultsWaitUntil);
            }
        }
    }

    /// <summary>Prepares a failure for the next withdrawal. Different ones may meet in the same withdrawal.</summary>
    public void Arm(DeviceFailure failure, FailureSettings settings)
    {
        lock (_lock)
        {
            _armed[failure] = settings;
        }
    }

    /// <summary>Forgets what has not happened yet, and brings the connection back.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _armed.Clear();
            (_disconnectedUntil, _resultsWaitUntil, _isResultDoubled) = (null, null, false);
        }
    }

    /// <summary>The device is about to pay out. Returns the notes that really leave it.</summary>
    public Notes Begin(Notes ordered)
    {
        lock (_lock)
        {
            _current = new Dictionary<DeviceFailure, FailureSettings>(_armed);
            _armed.Clear();

            return _current.ContainsKey(DeviceFailure.JamBeforeDispense) ? Notes.None
                : _current.TryGetValue(DeviceFailure.PartialDispense, out var partial) ? ordered.AtMost(partial.Amount ?? (ordered.Total / 2))
                : ordered;
        }
    }

    /// <summary>Returns the notes that the customer leaves behind.</summary>
    public Notes LeftBehind(Notes dispensed)
    {
        lock (_lock)
        {
            return _current.TryGetValue(DeviceFailure.CashRetracted, out var retracted)
                ? dispensed.AtMost(retracted.Amount ?? dispensed.Total)
                : Notes.None;
        }
    }

    /// <summary>The cash is out, and nobody has told the server yet.</summary>
    public void End()
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (_current.TryGetValue(DeviceFailure.DisconnectAfterDispense, out var disconnect))
            {
                _disconnectedUntil = disconnect.Seconds is { } seconds ? now.AddSeconds(seconds) : DateTimeOffset.MaxValue;
            }

            if (_current.TryGetValue(DeviceFailure.LateResult, out var late))
            {
                _resultsWaitUntil = now.AddSeconds(late.Seconds ?? DefaultDelay);
            }

            _isResultDoubled |= _current.ContainsKey(DeviceFailure.DuplicateResult);
            _current = [];
        }
    }

    /// <summary>Whether the result that is about to be sent goes out twice.</summary>
    public bool TakeDoubling()
    {
        lock (_lock)
        {
            var isDoubled = _isResultDoubled;
            _isResultDoubled = false;

            return isDoubled;
        }
    }

    private bool IsWaiting(DateTimeOffset? until) => until > clock.GetUtcNow();
}
