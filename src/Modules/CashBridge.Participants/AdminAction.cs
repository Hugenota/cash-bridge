namespace CashBridge.Participants;

/// <summary>One administrative change: who, what, and when. Rows are only added, and never contain a secret.</summary>
internal sealed class AdminAction(DateTimeOffset at, string actor, string action, string target)
{
    /// <summary>The actor of changes read from the configuration at startup.</summary>
    public const string Configuration = "configuration";

    public long Id { get; private init; }

    public DateTimeOffset At { get; private init; } = at;

    public string Actor { get; private init; } = actor;

    public string Action { get; private init; } = action;

    public string Target { get; private init; } = target;
}
