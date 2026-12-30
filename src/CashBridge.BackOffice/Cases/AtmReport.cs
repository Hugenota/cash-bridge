using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Cases;

/// <summary>
/// Finds what the ATM itself reported. The transaction keeps only the amount that counts, and after a decision this is the
/// amount from the decision.
/// </summary>
internal static class AtmReport
{
    /// <returns>Null when the ATM has never reported a result.</returns>
    public static HistoryEntry? Find(TransactionDetails transaction) =>
        transaction.History.FirstOrDefault(entry => entry.Name is "dispensed" or "impossible_result" or "cash_retracted")
            ?? transaction.History.FirstOrDefault(entry => entry.Name is "late_result");
}
