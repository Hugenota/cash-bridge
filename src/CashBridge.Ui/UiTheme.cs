namespace CashBridge.Ui;

/// <summary>The free Radzen Material theme in its light and dark version.</summary>
public static class UiTheme
{
    public const string CookieName = "CashBridge.Theme";

    private const string Light = "material";
    private const string Dark = "material-dark";

    /// <summary>The theme name becomes part of a stylesheet address, so any other cookie value is ignored.</summary>
    public static string FromCookie(string? value) => NameOf(IsDark(value));

    internal static bool IsDark(string? theme) => theme == Dark;

    internal static string NameOf(bool isDark) => isDark ? Dark : Light;

    /// <summary>The stylesheet with the colors of CashBridge for the theme.</summary>
    public static string ColorsOf(string? theme) =>
        $"_content/CashBridge.Ui/tokens-{(IsDark(theme) ? "dark" : "light")}.css";
}
