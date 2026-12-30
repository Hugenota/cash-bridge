namespace CashBridge.Ui;

/// <summary>The meaning of a result, shown by a color and an icon.</summary>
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

internal static class ResultTones
{
    /// <summary>The class in ui.css with a light background and a dark text in the color of the tone.</summary>
    public static string CssClass(this ResultTone tone) => $"tone-{tone.ToString().ToLowerInvariant()}";
}
