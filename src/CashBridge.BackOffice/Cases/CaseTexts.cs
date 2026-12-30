using CashBridge.BackOffice.Platform;
using CashBridge.BackOffice.Transactions;
using CashBridge.Ui;
using Microsoft.Extensions.Localization;

namespace CashBridge.BackOffice.Cases;

/// <summary>Sentences about cases that several screens use.</summary>
internal static class CaseTexts
{
    /// <summary>A new reason of the API is shown under its own name.</summary>
    public static string Reason(this IStringLocalizer texts, string reason) =>
        texts[$"Reason_{reason}"] is { ResourceNotFound: false } text ? text : reason;

    /// <summary>For example "Paid out 300.00".</summary>
    public static string Decision(this IStringLocalizer texts, DecisionKind kind, Money? dispensed) => kind == DecisionKind.CashDispensed
        ? texts["Decision_CashDispensed", dispensed is null ? texts["MoneyState_Unknown"] : TransactionEvents.Format(dispensed)]
        : texts[$"Decision_{kind}"];

    /// <summary>What the decision does with the money of the customer.</summary>
    public static string Effect(this IStringLocalizer texts, DecisionKind kind, Money? dispensed, Money ordered) => kind switch
    {
        DecisionKind.CashDispensed when dispensed == ordered => texts["Effect_TakeAll", TransactionEvents.Format(ordered)],
        DecisionKind.CashDispensed when dispensed is not null => texts[
            "Effect_Take",
            TransactionEvents.Format(dispensed),
            TransactionEvents.Format(ordered with { MinorUnits = ordered.MinorUnits - dispensed.MinorUnits })],
        DecisionKind.NothingDispensed => texts["Effect_Release", TransactionEvents.Format(ordered)],
        _ => texts["Effect_Nothing"],
    };

    /// <summary>For example "2 h 10 min". Never below one minute.</summary>
    public static string Duration(this IStringLocalizer texts, TimeSpan time) => time switch
    {
        { TotalDays: >= 1 } => texts["Duration_Days", (int)time.TotalDays, time.Hours],
        { TotalHours: >= 1 } => texts["Duration_Hours", time.Hours, time.Minutes],
        _ => texts["Duration_Minutes", Math.Max(1, time.Minutes)],
    };

    public static (ResultTone Tone, string? Icon) Appearance(CaseStatus status) => status switch
    {
        CaseStatus.Open => (ResultTone.Attention, null),
        CaseStatus.Proposed => (ResultTone.Info, "how_to_reg"),
        CaseStatus.Approved => (ResultTone.Info, null),
        _ => (ResultTone.Success, null),
    };
}
