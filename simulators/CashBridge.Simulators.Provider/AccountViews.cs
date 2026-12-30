using CashBridge.Simulators.Provider.Customers;

namespace CashBridge.Simulators.Provider;

internal static class AccountViews
{
    /// <summary>The account from the address of the page, or the first one when the address has none or a wrong one.</summary>
    public static AccountView Choose(this IReadOnlyList<AccountView> accounts, string? id) =>
        accounts.FirstOrDefault(account => Guid.TryParse(id, out var wanted) && account.Id == wanted) ?? accounts[0];
}
