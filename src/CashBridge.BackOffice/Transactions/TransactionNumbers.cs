namespace CashBridge.BackOffice.Transactions;

internal static class TransactionNumbers
{
    /// <summary>The beginning that the ATM and the bank show too. It is enough to find the transaction.</summary>
    public static string Shorten(Guid id) => id.ToString()[..13];
}
