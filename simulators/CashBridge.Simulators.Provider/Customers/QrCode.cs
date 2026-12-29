using System.Text.RegularExpressions;

namespace CashBridge.Simulators.Provider.Customers;

internal static partial class QrCode
{
    /// <summary>
    /// Returns the token, or null when the text is anything but the configured address followed by a token.
    /// The address is only compared and never opened, so a forged code cannot direct the application anywhere.
    /// </summary>
    public static string? ReadToken(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) && Token.IsMatch(text.AsSpan(prefix.Length)) ? text[prefix.Length..] : null;

    // 256 bits in base64url.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z")]
    private static partial Regex Token { get; }
}
