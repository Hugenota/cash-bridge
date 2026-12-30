using System.Globalization;
using System.Text.RegularExpressions;
using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Cases;

/// <summary>What a person has filled in so far. Nothing is chosen in advance.</summary>
public sealed partial class DecisionDraft
{
    public const int MinTextLength = 10;
    public const int MaxTextLength = 500;

    public DecisionKind? Kind { get; set; }

    public string? AmountText { get; set; }

    public string? Justification { get; set; }

    /// <summary>After new evidence the choice has to be made again. The explanation stays, because writing it takes time.</summary>
    public void ForgetChoice() => (Kind, AmountText) = (null, null);

    /// <summary>The amount from 0.01 to the ordered one, or null when the field holds something else.</summary>
    public Money? AmountUpTo(Money ordered) =>
        ParseMinorUnits(AmountText, ordered.Currency) is { } amount && amount > 0 && amount <= ordered.MinorUnits ? ordered with { MinorUnits = amount } : null;

    /// <summary>The API counts in the same way.</summary>
    public static bool IsExplained(string? text) => text?.Trim().Length is >= MinTextLength and <= MaxTextLength;

    /// <summary>Strict, because "300,50" could be read as thirty thousand. The currency may be missing, but not a different one.</summary>
    private static long? ParseMinorUnits(string? text, string currency)
    {
        var match = Amount().Match(text?.Trim() ?? string.Empty);

        return match.Success
            && match.Groups[2].Value is var symbol
            && (symbol.Length == 0 || symbol == currency || (symbol, currency) is ("z\u0142", "PLN") or ("\u20ac", "EUR"))
            && decimal.TryParse(match.Groups[1].Value.Replace(",", null, StringComparison.Ordinal), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            && amount < 1_000_000_000
            ? (long)(amount * 100)
            : null;
    }

    [GeneratedRegex(@"^((?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]{1,12})(?:\.[0-9]{1,2})?)[\s\u00a0]*(z\u0142|PLN|\u20ac|EUR)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();
}
