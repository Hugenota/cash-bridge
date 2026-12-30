namespace CashBridge.Ui;

/// <summary>The meaning of a result, shown by the color of <see cref="Components.ResultBlock"/>.</summary>
public enum ResultTone
{
    /// <summary>Work in progress, or a result that needs an explanation.</summary>
    Info,

    Success,

    /// <summary>The result is not known yet. Not a failure, but someone may have to act.</summary>
    Attention,

    /// <summary>Someone said no.</summary>
    Refused,

    /// <summary>Ended without moving money.</summary>
    Closed,
}
