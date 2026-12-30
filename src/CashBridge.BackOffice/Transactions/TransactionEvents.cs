using CashBridge.BackOffice.Platform;
using CashBridge.Ui.Components;
using Microsoft.Extensions.Localization;

namespace CashBridge.BackOffice.Transactions;

/// <summary>Turns a line in the history of a transaction into what a person reads.</summary>
internal static class TransactionEvents
{
    /// <summary>A new event of the API is shown under its own name.</summary>
    public static string NameOf(HistoryEntry entry, IStringLocalizer texts) =>
        texts[$"Event_{entry.Name}"] is { ResourceNotFound: false } text ? text : entry.Name;

    /// <summary>Who did it, and the numbers that belong to it.</summary>
    /// <param name="entry">The line of the history.</param>
    /// <param name="texts">The texts of the BackOffice.</param>
    /// <param name="names">Null until the names are loaded.</param>
    /// <param name="employees">The names of known employees by their identifiers.</param>
    public static string DetailOf(
        HistoryEntry entry, IStringLocalizer texts, NameDirectory? names, IReadOnlyDictionary<string, string>? employees = null)
    {
        var actor = entry.Actor.Split(':', 2) switch
        {
            ["system"] => texts["Actor_System"].Value,
            ["device", _] => texts["Actor_Atm"],
            ["staff", var id] => employees?.GetValueOrDefault(id) ?? texts["Actor_Staff"],
            ["client", var client] => names?.ClientName(client) ?? client,
            _ => entry.Actor,
        };

        return actor
            + (entry.JournalSequence is { } number ? texts["Actor_JournalEntry", number].Value : null)
            + (entry.Reason is null ? null : $": {entry.Reason}")
            + (entry.Amount is null ? null : $" \u00b7 {Format(entry.Amount)}")
            + (entry.Retracted is { MinorUnits: > 0 } retracted ? $" \u00b7 {texts["Event_TakenBack", Format(retracted)]}" : null);
    }

    public static string Format(Money amount) => MoneyDisplay.Format(amount.MinorUnits, amount.Currency);
}
