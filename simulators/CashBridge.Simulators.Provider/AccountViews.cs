using CashBridge.Simulators.Provider.Customers;

namespace CashBridge.Simulators.Provider;

internal static class AccountViews
{
    /// <summary>The account from the address of the page, or the first one when the address has none.</summary>
    public static AccountView Choose(this IReadOnlyList<AccountView> accounts, Guid? id) =>
        accounts.FirstOrDefault(account => account.Id == id) ?? accounts[0];
}
